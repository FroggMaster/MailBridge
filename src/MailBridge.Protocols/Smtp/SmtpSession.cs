using System.Globalization;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Protocols.Server;
using MimeKit;

namespace MailBridge.Protocols.Smtp;

/// <summary>One SMTP submission connection's state machine and command handlers.</summary>
internal sealed class SmtpSession
{
    private const int MaximumCommandLine = 8192;
    private const int MaximumAuthLine = 8192;
    private const int DefaultMaxMessageSize = 30 * 1024 * 1024;

    private readonly IMailStore _store;
    private readonly IBlobStore _blobs;
    private readonly SmtpOptions _options;
    private readonly ProtocolConnection _connection;
    private readonly ITlsContextFactory _tlsContextFactory;
    private readonly LocalAccountAuthenticator _authenticator;
    private readonly Func<string, string, bool> _senderAllowed;
    private readonly bool _allowStartTls;
    private readonly bool _implicitTls;
    private readonly string _hostName;

    private bool _greeted;
    private Account? _account;
    private string? _mailFrom;
    private readonly List<string> _recipients = [];

    /// <summary>Initializes a new instance of the <see cref="SmtpSession"/> class.</summary>
    /// <param name="store">The metadata and queue store.</param>
    /// <param name="blobs">The payload store.</param>
    /// <param name="options">The SMTP options.</param>
    /// <param name="connection">The accepted connection.</param>
    /// <param name="tlsContextFactory">The TLS factory used for STARTTLS.</param>
    /// <param name="authenticate">The host supplied local credential check.</param>
    /// <param name="senderAllowed">The host supplied envelope sender check, called as (authenticatedAddress, envelopeSender).</param>
    /// <param name="allowStartTls">Whether this plaintext listener offers STARTTLS.</param>
    /// <param name="implicitTls">Whether this listener uses implicit TLS.</param>
    public SmtpSession(
        IMailStore store,
        IBlobStore blobs,
        SmtpOptions options,
        ProtocolConnection connection,
        ITlsContextFactory tlsContextFactory,
        Func<string, string, bool> authenticate,
        Func<string, string, bool> senderAllowed,
        bool allowStartTls,
        bool implicitTls)
    {
        _store = store;
        _blobs = blobs;
        _options = options;
        _connection = connection;
        _tlsContextFactory = tlsContextFactory;
        _senderAllowed = senderAllowed;
        _allowStartTls = allowStartTls;
        _implicitTls = implicitTls;
        string machineName = Environment.MachineName;
        _hostName = string.IsNullOrWhiteSpace(machineName) ? "localhost" : machineName;
        _authenticator = new LocalAccountAuthenticator(authenticate, "SMTP", connection.RemoteEndPoint);
    }

    private bool StartTlsAvailable => _allowStartTls && !_implicitTls && !_connection.IsEncrypted;

    private long MaxMessageSize => _options.MaxMessageSizeBytes > 0 ? _options.MaxMessageSizeBytes : DefaultMaxMessageSize;

    /// <summary>Runs the session until the client quits, disconnects or the server stops.</summary>
    /// <param name="cancellationToken">Canceled when the server is shutting down.</param>
    /// <returns>A task that completes when the session ends.</returns>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WriteLineAsync("220 " + _hostName + " MailBridge ESMTP ready", cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await _connection.ReadLineAsync(MaximumCommandLine, cancellationToken).ConfigureAwait(false);
                }
                catch (ProtocolLineTooLongException)
                {
                    await WriteLineAsync("500 5.5.2 Command line too long", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (line is null)
                {
                    break;
                }

                bool close = await DispatchAsync(line, cancellationToken).ConfigureAwait(false);
                if (close)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task<bool> DispatchAsync(string line, CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteCommandAsync(line, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthenticationLockedOutException)
        {
            await WriteLineAsync("421 4.7.0 Too many failed authentication attempts", cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ProtocolLineTooLongException)
        {
            await WriteLineAsync("500 5.5.2 Line too long", cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
#pragma warning disable CA1031 // A malformed request must produce a temporary failure, not terminate the process.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            MailBridgeLog.Error("Smtp", "Command failed: " + ex.GetType().Name + ": " + ex.Message);
            await WriteLineAsync("451 4.3.0 Temporary local problem", cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    private async Task<bool> ExecuteCommandAsync(string line, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            await WriteLineAsync("500 5.5.2 Error: bad syntax", cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (line[0] is ' ' or '\t')
        {
            await WriteLineAsync("500 5.5.2 Error: bad syntax", cancellationToken).ConfigureAwait(false);
            return false;
        }

        int separator = line.IndexOf(' ');
        string command = (separator < 0 ? line : line[..separator]).ToUpperInvariant();
        string rest = separator < 0 ? string.Empty : line[(separator + 1)..].Trim();

        switch (command)
        {
            case "EHLO":
                await HandleHelloAsync(rest, extended: true, cancellationToken).ConfigureAwait(false);
                return false;
            case "HELO":
                await HandleHelloAsync(rest, extended: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "NOOP":
                await WriteLineAsync("250 2.0.0 Ok", cancellationToken).ConfigureAwait(false);
                return false;
            case "RSET":
                ResetTransaction();
                await WriteLineAsync("250 2.0.0 Ok", cancellationToken).ConfigureAwait(false);
                return false;
            case "QUIT":
                await WriteLineAsync("221 2.0.0 Bye", cancellationToken).ConfigureAwait(false);
                return true;
            case "VRFY":
                await WriteLineAsync(
                    "252 2.5.2 Cannot VRFY user, but will accept message and attempt delivery",
                    cancellationToken).ConfigureAwait(false);
                return false;
            case "STARTTLS":
                return await HandleStartTlsAsync(cancellationToken).ConfigureAwait(false);
            case "AUTH":
                await HandleAuthAsync(rest, cancellationToken).ConfigureAwait(false);
                return false;
            case "MAIL":
                await HandleMailAsync(rest, cancellationToken).ConfigureAwait(false);
                return false;
            case "RCPT":
                await HandleRcptAsync(rest, cancellationToken).ConfigureAwait(false);
                return false;
            case "DATA":
                await HandleDataAsync(cancellationToken).ConfigureAwait(false);
                return false;
            default:
                await WriteLineAsync("500 5.5.1 Command not recognized", cancellationToken).ConfigureAwait(false);
                return false;
        }
    }

    private async Task HandleHelloAsync(string rest, bool extended, CancellationToken cancellationToken)
    {
        if (rest.Length == 0)
        {
            await WriteLineAsync(
                "501 5.5.4 Syntax: " + (extended ? "EHLO" : "HELO") + " hostname",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        string clientName = rest;
        ResetTransaction();
        _greeted = true;
        if (!extended)
        {
            await WriteLineAsync("250 " + _hostName + " Hello " + clientName, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteLineAsync("250-" + _hostName + " Hello " + clientName, cancellationToken).ConfigureAwait(false);
        await WriteLineAsync("250-SIZE " + MaxMessageSize.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        await WriteLineAsync("250-8BITMIME", cancellationToken).ConfigureAwait(false);
        await WriteLineAsync("250-SMTPUTF8", cancellationToken).ConfigureAwait(false);
        if (StartTlsAvailable)
        {
            await WriteLineAsync("250-STARTTLS", cancellationToken).ConfigureAwait(false);
        }

        await WriteLineAsync("250 AUTH PLAIN LOGIN", cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HandleStartTlsAsync(CancellationToken cancellationToken)
    {
        if (!StartTlsAvailable)
        {
            await WriteLineAsync("503 5.5.1 STARTTLS not available", cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (_account is not null)
        {
            await WriteLineAsync("503 5.5.1 STARTTLS not permitted after authentication", cancellationToken).ConfigureAwait(false);
            return false;
        }

        await WriteLineAsync("220 2.0.0 Ready to start TLS", cancellationToken).ConfigureAwait(false);
        try
        {
            await _connection.UpgradeToTlsAsync(_tlsContextFactory, cancellationToken).ConfigureAwait(false);
            _greeted = false;
            ResetTransaction();
            return false;
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or InvalidOperationException)
        {
            MailBridgeLog.Warn("Smtp", "STARTTLS handshake failed: " + ex.Message);
            return true;
        }
    }

    private async Task HandleAuthAsync(string rest, CancellationToken cancellationToken)
    {
        if (!_greeted)
        {
            await WriteLineAsync("503 5.5.1 Send EHLO first", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_account is not null)
        {
            await WriteLineAsync("503 5.5.1 Already authenticated", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_mailFrom is not null)
        {
            await WriteLineAsync("503 5.5.1 AUTH not permitted during a mail transaction", cancellationToken).ConfigureAwait(false);
            return;
        }

        int separator = rest.IndexOf(' ');
        string mechanism = (separator < 0 ? rest : rest[..separator]).ToUpperInvariant();
        string? initial = separator < 0 ? null : rest[(separator + 1)..].Trim();
        if (string.IsNullOrEmpty(initial))
        {
            initial = null;
        }

        if (mechanism.Length == 0)
        {
            await WriteLineAsync("501 5.5.4 Syntax: AUTH mechanism", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (mechanism == "PLAIN")
        {
            string response;
            if (initial is null)
            {
                await WriteLineAsync("334 ", cancellationToken).ConfigureAwait(false);
                response = await ReadAuthLineAsync(cancellationToken).ConfigureAwait(false);
                if (response == "*")
                {
                    await WriteLineAsync("501 5.7.0 Authentication canceled", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                response = initial == "=" ? string.Empty : initial;
            }

            if (!TryDecodeBase64(response, out string decoded))
            {
                await WriteLineAsync("501 5.5.2 Cannot decode response", cancellationToken).ConfigureAwait(false);
                return;
            }

            string[] parts = decoded.Split('\0');
            string username = parts.Length >= 2 ? parts[1] : string.Empty;
            string password = parts.Length >= 3 ? parts[2] : string.Empty;
            await FinishAuthenticationAsync(username, password, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (mechanism == "LOGIN")
        {
            string username;
            if (initial is not null)
            {
                if (!TryDecodeBase64(initial, out username))
                {
                    await WriteLineAsync("501 5.5.2 Cannot decode response", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                await WriteLineAsync("334 VXNlcm5hbWU6", cancellationToken).ConfigureAwait(false);
                string response = await ReadAuthLineAsync(cancellationToken).ConfigureAwait(false);
                if (response == "*")
                {
                    await WriteLineAsync("501 5.7.0 Authentication canceled", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (!TryDecodeBase64(response, out username))
                {
                    await WriteLineAsync("501 5.5.2 Cannot decode response", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            await WriteLineAsync("334 UGFzc3dvcmQ6", cancellationToken).ConfigureAwait(false);
            string passwordResponse = await ReadAuthLineAsync(cancellationToken).ConfigureAwait(false);
            if (passwordResponse == "*")
            {
                await WriteLineAsync("501 5.7.0 Authentication canceled", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!TryDecodeBase64(passwordResponse, out string password))
            {
                await WriteLineAsync("501 5.5.2 Cannot decode response", cancellationToken).ConfigureAwait(false);
                return;
            }

            await FinishAuthenticationAsync(username, password, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteLineAsync("504 5.5.4 Unrecognized authentication type", cancellationToken).ConfigureAwait(false);
    }

    private static bool TryDecodeBase64(string text, out string decoded)
    {
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(text));
            return true;
        }
        catch (FormatException)
        {
            decoded = string.Empty;
            return false;
        }
    }

    private async Task<string> ReadAuthLineAsync(CancellationToken cancellationToken)
    {
        string? line = await _connection.ReadLineAsync(MaximumAuthLine, cancellationToken).ConfigureAwait(false);
        if (line is null)
        {
            throw new EndOfStreamException("The connection closed during authentication.");
        }

        return line.Trim();
    }

    private async Task FinishAuthenticationAsync(
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        Account? account = null;
        if (await _authenticator.VerifyAsync(username, password, cancellationToken).ConfigureAwait(false))
        {
            account = await _store.FindAccountByAddressAsync(username.Trim(), cancellationToken).ConfigureAwait(false);
            if (account is not { Enabled: true })
            {
                account = null;
            }
        }

        if (account is null)
        {
            await WriteLineAsync("535 5.7.8 Authentication credentials invalid", cancellationToken).ConfigureAwait(false);
            return;
        }

        _account = account;
        Dictionary<string, object?> properties = new(StringComparer.Ordinal)
        {
            ["account"] = account.Address,
            ["remote"] = _connection.RemoteEndPoint?.ToString() ?? "unknown",
        };
        MailBridgeLog.Info("Smtp", "Session authenticated.", properties);
        await WriteLineAsync("235 2.7.0 Authentication successful", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleMailAsync(string rest, CancellationToken cancellationToken)
    {
        if (!_greeted)
        {
            await WriteLineAsync("503 5.5.1 Send HELO/EHLO first", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_account is null)
        {
            await WriteLineAsync("530 5.7.0 Authentication required", cancellationToken).ConfigureAwait(false);
            return;
        }

        string authenticatedAddress = _account.Address;
        if (!rest.StartsWith("FROM:", StringComparison.OrdinalIgnoreCase))
        {
            await WriteLineAsync("501 5.5.4 Syntax: MAIL FROM:<address>", cancellationToken).ConfigureAwait(false);
            return;
        }

        string value = rest[5..].Trim();
        if (!TryParsePathAndParameters(value, out string addressToken, out string parameterText))
        {
            await WriteLineAsync("501 5.5.4 Syntax: MAIL FROM:<address>", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryNormalizeAddress(addressToken, out string sender))
        {
            await WriteLineAsync("501 5.1.7 Bad sender address syntax", cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (string parameter in SplitParameters(parameterText))
        {
            string upper = parameter.ToUpperInvariant();
            if (upper.StartsWith("SIZE=", StringComparison.Ordinal))
            {
                if (!long.TryParse(upper[5..], NumberStyles.None, CultureInfo.InvariantCulture, out long declaredSize)
                    || declaredSize < 0)
                {
                    await WriteLineAsync("501 5.5.4 Invalid SIZE parameter", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (declaredSize > MaxMessageSize)
                {
                    await WriteLineAsync("552 5.3.4 Message size exceeds fixed maximum message size", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (upper.StartsWith("BODY=", StringComparison.Ordinal))
            {
                string bodyValue = upper[5..];
                if (bodyValue is not ("7BIT" or "8BITMIME"))
                {
                    await WriteLineAsync("555 5.5.4 Unsupported BODY value", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (upper == "SMTPUTF8")
            {
                continue;
            }
            else if (upper.StartsWith("AUTH=", StringComparison.Ordinal))
            {
                continue;
            }
            else
            {
                await WriteLineAsync("555 5.5.4 Unsupported MAIL FROM parameter", cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (!_senderAllowed(authenticatedAddress, sender))
        {
            await WriteLineAsync("550 5.7.1 Sender address not allowed for this account", cancellationToken).ConfigureAwait(false);
            return;
        }

        ResetTransaction();
        _mailFrom = sender;
        await WriteLineAsync("250 2.1.0 Ok", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRcptAsync(string rest, CancellationToken cancellationToken)
    {
        if (!_greeted)
        {
            await WriteLineAsync("503 5.5.1 Send HELO/EHLO first", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_account is null)
        {
            await WriteLineAsync("530 5.7.0 Authentication required", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_mailFrom is null)
        {
            await WriteLineAsync("503 5.5.1 Need MAIL command", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!rest.StartsWith("TO:", StringComparison.OrdinalIgnoreCase))
        {
            await WriteLineAsync("501 5.5.4 Syntax: RCPT TO:<address>", cancellationToken).ConfigureAwait(false);
            return;
        }

        string value = rest[3..].Trim();
        if (!TryParsePathAndParameters(value, out string addressToken, out string parameterText))
        {
            await WriteLineAsync("501 5.5.4 Syntax: RCPT TO:<address>", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryNormalizeAddress(addressToken, out string recipient))
        {
            await WriteLineAsync("501 5.1.3 Bad recipient address syntax", cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (string parameter in SplitParameters(parameterText))
        {
            string upper = parameter.ToUpperInvariant();
            if (upper.StartsWith("NOTIFY=", StringComparison.Ordinal))
            {
                string notify = upper[7..];
                if (!IsValidNotify(notify))
                {
                    await WriteLineAsync("501 5.5.4 Invalid NOTIFY parameter", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                await WriteLineAsync("555 5.5.4 Unsupported RCPT TO parameter", cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (!_recipients.Contains(recipient, StringComparer.OrdinalIgnoreCase))
        {
            _recipients.Add(recipient);
        }

        await WriteLineAsync("250 2.1.5 Ok", cancellationToken).ConfigureAwait(false);
    }

    private static bool IsValidNotify(string value)
    {
        if (value == "NEVER")
        {
            return true;
        }

        string[] parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        foreach (string part in parts)
        {
            if (part is not ("SUCCESS" or "FAILURE" or "DELAY"))
            {
                return false;
            }
        }

        return true;
    }

    private async Task HandleDataAsync(CancellationToken cancellationToken)
    {
        if (!_greeted)
        {
            await WriteLineAsync("503 5.5.1 Send HELO/EHLO first", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_account is null)
        {
            await WriteLineAsync("530 5.7.0 Authentication required", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_mailFrom is null)
        {
            await WriteLineAsync("503 5.5.1 Need MAIL command", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_recipients.Count == 0)
        {
            await WriteLineAsync("503 5.5.1 Need RCPT command", cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteLineAsync("354 End data with <CR><LF>.<CR><LF>", cancellationToken).ConfigureAwait(false);
        long maxSize = MaxMessageSize;
        int maxDataLine = (int)Math.Min(int.MaxValue - 1024L, Math.Max(1024L, maxSize + 1024L));
        using MemoryStream message = new();
        long total = 0;
        bool oversize = false;

        while (true)
        {
            byte[]? line;
            try
            {
                line = await _connection.ReadLineBytesAsync(maxDataLine, cancellationToken).ConfigureAwait(false);
            }
            catch (ProtocolLineTooLongException)
            {
                oversize = true;
                message.SetLength(0);
                continue;
            }

            if (line is null)
            {
                throw new EndOfStreamException("The connection closed during DATA.");
            }

            if (line.Length == 1 && line[0] == (byte)'.')
            {
                break;
            }

            if (line.Length > 0 && line[0] == (byte)'.')
            {
                line = line[1..];
            }

            if (!oversize)
            {
                if (total + line.Length + 2 > maxSize)
                {
                    oversize = true;
                    message.SetLength(0);
                }
                else
                {
                    message.Write(line);
                    message.Write("\r\n"u8);
                    total += line.Length + 2;
                }
            }
        }

        if (oversize || message.Length > maxSize)
        {
            ResetTransaction();
            await WriteLineAsync("552 5.3.4 Message size exceeds fixed maximum message size", cancellationToken).ConfigureAwait(false);
            return;
        }

        byte[] content = message.ToArray();
        await QueueMessageAsync(content, cancellationToken).ConfigureAwait(false);
    }

    private async Task QueueMessageAsync(byte[] content, CancellationToken cancellationToken)
    {
        if (_account is null || _mailFrom is null)
        {
            return;
        }

        MimeMessage parsed;
        try
        {
            parsed = MimeMessage.Load(new MemoryStream(content, writable: false));
        }
        catch (Exception ex) when (ex is FormatException or ParseException or IOException or ArgumentException or InvalidOperationException)
        {
            ResetTransaction();
            await WriteLineAsync("554 5.6.0 Message could not be parsed", cancellationToken).ConfigureAwait(false);
            return;
        }

        using (parsed)
        {
            List<string> to = ExtractAddresses(parsed.To);
            List<string> cc = ExtractAddresses(parsed.Cc);
            List<string> bcc = ExtractAddresses(parsed.Bcc);
            foreach (string recipient in _recipients)
            {
                if (!ContainsAddress(to, recipient)
                    && !ContainsAddress(cc, recipient)
                    && !ContainsAddress(bcc, recipient))
                {
                    to.Add(recipient);
                }
            }

            string computedHash = Convert.ToHexStringLower(SHA256.HashData(content));
            OutgoingMessage outgoing = new(
                Guid.NewGuid(),
                _account.Id,
                _mailFrom,
                to,
                cc,
                bcc,
                parsed.Subject ?? string.Empty,
                computedHash,
                content.LongLength,
                OutgoingState.Pending,
                0,
                null,
                DateTimeOffset.UtcNow,
                null,
                Guid.NewGuid().ToString("N"));

            try
            {
                string storedHash = await _blobs.WriteAsync(_account.Id, content, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(storedHash)
                    && !string.Equals(storedHash, computedHash, StringComparison.Ordinal))
                {
                    outgoing = outgoing with { ContentHash = storedHash };
                }

                OutgoingMessage queued = await _store.EnqueueOutgoingAsync(outgoing, cancellationToken).ConfigureAwait(false);
                Dictionary<string, object?> properties = new(StringComparer.Ordinal)
                {
                    ["account"] = _account.Id.ToString("D", CultureInfo.InvariantCulture),
                    ["queueId"] = queued.Id.ToString("D", CultureInfo.InvariantCulture),
                    ["submissionId"] = queued.SubmissionId ?? string.Empty,
                    ["size"] = content.LongLength,
                };
                MailBridgeLog.Info("Smtp", "Message queued.", properties);
                ResetTransaction();
                await WriteLineAsync("250 2.0.0 Ok: queued", cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
#pragma warning disable CA1031 // Any store or payload failure must be reported as a temporary failure, never as success.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                MailBridgeLog.Error("Smtp", "Queueing failed: " + ex.GetType().Name + ": " + ex.Message);
                ResetTransaction();
                await WriteLineAsync("451 4.3.0 Temporary local problem", cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static List<string> ExtractAddresses(InternetAddressList? addresses)
    {
        List<string> result = [];
        if (addresses is null)
        {
            return result;
        }

        foreach (InternetAddress address in addresses)
        {
            if (address is MailboxAddress mailbox)
            {
                if (!string.IsNullOrWhiteSpace(mailbox.Address))
                {
                    result.Add(mailbox.Address);
                }
            }
            else if (address is GroupAddress group)
            {
                foreach (var member in group.Members)
                {
                    if (member is MailboxAddress groupMailbox && !string.IsNullOrWhiteSpace(groupMailbox.Address))
                    {
                        result.Add(groupMailbox.Address);
                    }
                }
            }
        }

        return result;
    }

    private static bool ContainsAddress(List<string> addresses, string candidate)
    {
        foreach (string address in addresses)
        {
            if (string.Equals(address, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParsePathAndParameters(string value, out string address, out string parameters)
    {
        address = string.Empty;
        parameters = string.Empty;
        if (value.Length == 0)
        {
            return false;
        }

        if (value[0] == '<')
        {
            int end = value.IndexOf('>', StringComparison.Ordinal);
            if (end < 0)
            {
                return false;
            }

            address = value[1..end];
            parameters = value[(end + 1)..].Trim();
            return true;
        }

        int space = value.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0)
        {
            address = value;
            return true;
        }

        address = value[..space];
        parameters = value[(space + 1)..].Trim();
        return true;
    }

    private static bool TryNormalizeAddress(string value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string candidate = value.Trim();
        if (MailboxAddress.TryParse(candidate, out MailboxAddress? mailbox) && mailbox is not null)
        {
            candidate = mailbox.Address;
        }

        candidate = candidate.Trim();
        if (candidate.Length == 0
            || !candidate.Contains('@', StringComparison.Ordinal)
            || candidate.Any(char.IsWhiteSpace))
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    private static string[] SplitParameters(string parameters)
    {
        return parameters.Length == 0
            ? []
            : parameters.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private void ResetTransaction()
    {
        _mailFrom = null;
        _recipients.Clear();
    }

    private Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        return _connection.WriteLineAsync(line, cancellationToken);
    }
}
