using System.Globalization;
using System.Security.Authentication;
using System.Text;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Protocols.Server;
using MimeKit;

namespace MailBridge.Protocols.Imap;

/// <summary>One IMAP connection's state machine and command handlers.</summary>
internal sealed class ImapSession
{
    private const int MaximumLiteralBytes = 64 * 1024 * 1024;
    private const int MaximumLineLength = 64 * 1024;
    private const string FolderDeletedFlag = "\\MailBridgeDeleted";
    private const string ServerVersion = "0.1.0";
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(5);

    private enum SessionState
    {
        NotAuthenticated,
        Authenticated,
        Selected,
    }

    private readonly IMailStore _store;
    private readonly IBlobStore _blobs;
    private readonly ImapOptions _options;
    private readonly ProtocolConnection _connection;
    private readonly ImapCommandReader _reader;
    private readonly LocalAccountAuthenticator _authenticator;
    private readonly ImapSubscriptions _subscriptions;
    private readonly ITlsContextFactory _tlsContextFactory;
    private readonly bool _startTlsAvailable;
    private SessionState _state = SessionState.NotAuthenticated;
    private Account? _account;
    private ImapSelectedMailbox? _selected;

    /// <summary>Initializes a new instance of the <see cref="ImapSession"/> class.</summary>
    /// <param name="store">The metadata store.</param>
    /// <param name="blobs">The payload store.</param>
    /// <param name="options">The IMAP options.</param>
    /// <param name="connection">The accepted connection.</param>
    /// <param name="subscriptions">The shared subscription state.</param>
    /// <param name="tlsContextFactory">The TLS factory used for STARTTLS.</param>
    /// <param name="authenticate">The host supplied local credential check.</param>
    /// <param name="allowStartTls">Whether this listener is a plaintext listener that offers STARTTLS.</param>
    /// <param name="implicitTls">Whether this listener uses implicit TLS.</param>
    public ImapSession(
        IMailStore store,
        IBlobStore blobs,
        ImapOptions options,
        ProtocolConnection connection,
        ImapSubscriptions subscriptions,
        ITlsContextFactory tlsContextFactory,
        Func<string, string, bool> authenticate,
        bool allowStartTls,
        bool implicitTls)
    {
        _store = store;
        _blobs = blobs;
        _options = options;
        _connection = connection;
        _subscriptions = subscriptions;
        _tlsContextFactory = tlsContextFactory;
        _startTlsAvailable = allowStartTls && !implicitTls;
        _reader = new ImapCommandReader(connection, MaximumLiteralBytes);
        _authenticator = new LocalAccountAuthenticator(authenticate, "IMAP", connection.RemoteEndPoint);
    }

    private string Capabilities => ImapCapabilities.Build(_startTlsAvailable && !_connection.IsEncrypted);

    /// <summary>Runs the session until the client logs out, disconnects or the server stops.</summary>
    /// <param name="cancellationToken">Canceled when the server is shutting down.</param>
    /// <returns>A task that completes when the session ends.</returns>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            string serverName = string.IsNullOrWhiteSpace(_options.ServerName) ? "MailBridge" : _options.ServerName;
            await _connection.WriteLineAsync(
                "* OK [CAPABILITY " + Capabilities + "] " + serverName + " ready",
                cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                ImapCommand? command;
                try
                {
                    command = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (ProtocolLineTooLongException)
                {
                    await _connection.WriteLineAsync("* BAD Command line too long", cancellationToken).ConfigureAwait(false);
                    continue;
                }
                catch (ProtocolLiteralTooLongException)
                {
                    await _connection.WriteLineAsync("* BAD Literal too large", cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (ImapSyntaxException ex)
                {
                    await _connection.WriteLineAsync(
                        (ex.Tag ?? "*") + " BAD " + Sanitize(ex.Message),
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (command is null)
                {
                    break;
                }

                if (command.Tag.Length == 0)
                {
                    await _connection.WriteLineAsync("* BAD Empty command", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (command.Name.Length == 0)
                {
                    await _connection.WriteLineAsync(command.Tag + " BAD Missing command", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                bool close = await DispatchAsync(command, cancellationToken).ConfigureAwait(false);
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

    private async Task<bool> DispatchAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteCommandAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (ImapSyntaxException ex)
        {
            await WriteLineAsync((ex.Tag ?? command.Tag) + " BAD " + Sanitize(ex.Message), cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (AuthenticationLockedOutException)
        {
            await WriteLineAsync("* BYE Too many failed authentication attempts", cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (FormatException ex)
        {
            await WriteLineAsync(command.Tag + " BAD " + Sanitize(ex.Message), cancellationToken).ConfigureAwait(false);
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
#pragma warning disable CA1031 // A malformed request must produce an error response, not terminate the process.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Dictionary<string, object?> properties = new(StringComparer.Ordinal)
            {
                ["command"] = command.Name,
                ["error"] = ex.GetType().Name + ": " + ex.Message,
            };
            MailBridgeLog.Error("Imap", "Command failed.", properties);
            await WriteLineAsync(command.Tag + " NO [SERVERBUG] Internal error", cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    private async Task<bool> ExecuteCommandAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        switch (command.Name)
        {
            case "CAPABILITY":
                await WriteLineAsync("* CAPABILITY " + Capabilities, cancellationToken).ConfigureAwait(false);
                await WriteLineAsync(command.Tag + " OK CAPABILITY completed", cancellationToken).ConfigureAwait(false);
                return false;
            case "NOOP":
                await HandleNoopAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "LOGOUT":
                await WriteLineAsync("* BYE MailBridge logging out", cancellationToken).ConfigureAwait(false);
                await WriteLineAsync(command.Tag + " OK LOGOUT completed", cancellationToken).ConfigureAwait(false);
                return true;
            case "ID":
                await WriteLineAsync(
                    "* ID (\"name\" \"MailBridge\" \"version\" \"" + ServerVersion + "\")",
                    cancellationToken).ConfigureAwait(false);
                await WriteLineAsync(command.Tag + " OK ID completed", cancellationToken).ConfigureAwait(false);
                return false;
            case "LOGIN":
                await HandleLoginAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "AUTHENTICATE":
                await HandleAuthenticateAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "STARTTLS":
                return await HandleStartTlsAsync(command, cancellationToken).ConfigureAwait(false);
            case "LIST":
                await HandleListAsync(command, cancellationToken, lsub: false).ConfigureAwait(false);
                return false;
            case "LSUB":
                await HandleListAsync(command, cancellationToken, lsub: true).ConfigureAwait(false);
                return false;
            case "STATUS":
                await HandleStatusAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "NAMESPACE":
                await HandleNamespaceAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "SELECT":
                await HandleSelectAsync(command, readOnly: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "EXAMINE":
                await HandleSelectAsync(command, readOnly: true, cancellationToken).ConfigureAwait(false);
                return false;
            case "CREATE":
                await HandleCreateAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "DELETE":
                await HandleDeleteAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "RENAME":
                await HandleRenameAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "SUBSCRIBE":
                await HandleSubscribeAsync(command, subscribe: true, cancellationToken).ConfigureAwait(false);
                return false;
            case "UNSUBSCRIBE":
                await HandleSubscribeAsync(command, subscribe: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "APPEND":
                await HandleAppendAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "IDLE":
                await HandleIdleAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "FETCH":
                await HandleFetchAsync(command, command.Arguments, uidCommand: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "STORE":
                await HandleStoreAsync(command, command.Arguments, uidCommand: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "SEARCH":
                await HandleSearchAsync(command, command.Arguments, uidCommand: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "COPY":
                await HandleCopyOrMoveAsync(command, command.Arguments, uidCommand: false, move: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "MOVE":
                await HandleCopyOrMoveAsync(command, command.Arguments, uidCommand: false, move: true, cancellationToken).ConfigureAwait(false);
                return false;
            case "EXPUNGE":
                await HandleExpungeAsync(command, command.Arguments, uidCommand: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "CLOSE":
                await HandleCloseAsync(command, cancel: false, cancellationToken).ConfigureAwait(false);
                return false;
            case "UNSELECT":
                await HandleCloseAsync(command, cancel: true, cancellationToken).ConfigureAwait(false);
                return false;
            case "CHECK":
                await HandleCheckAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            case "UID":
                await HandleUidAsync(command, cancellationToken).ConfigureAwait(false);
                return false;
            default:
                await WriteLineAsync(command.Tag + " BAD Unknown command", cancellationToken).ConfigureAwait(false);
                return false;
        }
    }

    private async Task<bool> RequireAuthenticatedAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (_state != SessionState.NotAuthenticated && _account is not null)
        {
            return true;
        }

        await WriteLineAsync(command.Tag + " NO Authenticate first", cancellationToken).ConfigureAwait(false);
        return false;
    }

    private async Task<bool> RequireSelectedAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (_selected is not null)
        {
            return true;
        }

        await WriteLineAsync(command.Tag + " NO No mailbox selected", cancellationToken).ConfigureAwait(false);
        return false;
    }

    private async Task HandleLoginAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (_state != SessionState.NotAuthenticated)
        {
            await WriteLineAsync(command.Tag + " BAD Already authenticated", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Arguments.Count != 2)
        {
            throw new ImapSyntaxException("LOGIN requires a username and a password.", command.Tag);
        }

        string username = command.Arguments[0].Text;
        string password = command.Arguments[1].Text;
        Account? account = await ResolveAccountAsync(username, password, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            await WriteLineAsync(command.Tag + " NO [AUTHENTICATIONFAILED] Authentication failed", cancellationToken).ConfigureAwait(false);
            return;
        }

        CompleteAuthentication(account);
        await WriteLineAsync(command.Tag + " OK [CAPABILITY " + Capabilities + "] Logged in", cancellationToken).ConfigureAwait(false);
    }

    private async Task<Account?> ResolveAccountAsync(string username, string password, CancellationToken cancellationToken)
    {
        if (!await _authenticator.VerifyAsync(username, password, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Account? account = await _store.FindAccountByAddressAsync(username.Trim(), cancellationToken).ConfigureAwait(false);
        return account is { Enabled: true } ? account : null;
    }

    private void CompleteAuthentication(Account account)
    {
        _account = account;
        _selected = null;
        _state = SessionState.Authenticated;
        Dictionary<string, object?> properties = new(StringComparer.Ordinal)
        {
            ["account"] = account.Address,
            ["remote"] = _connection.RemoteEndPoint?.ToString() ?? "unknown",
        };
        MailBridgeLog.Info("Imap", "Session authenticated.", properties);
    }

    private async Task HandleAuthenticateAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (_state != SessionState.NotAuthenticated)
        {
            await WriteLineAsync(command.Tag + " BAD Already authenticated", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Arguments.Count is < 1 or > 2)
        {
            throw new ImapSyntaxException("AUTHENTICATE requires a mechanism.", command.Tag);
        }

        string mechanism = command.Arguments[0].Text.ToUpperInvariant();
        string? initialResponse = command.Arguments.Count == 2
            ? (command.Arguments[1].Text == "=" ? string.Empty : command.Arguments[1].Text)
            : null;

        if (mechanism == "PLAIN")
        {
            string? response = initialResponse;
            if (response is null)
            {
                await WriteLineAsync("+ ", cancellationToken).ConfigureAwait(false);
                response = await ReadContinuationLineAsync(cancellationToken).ConfigureAwait(false);
            }

            byte[] payload;
            try
            {
                payload = Convert.FromBase64String(response);
            }
            catch (FormatException)
            {
                await WriteLineAsync(command.Tag + " BAD Invalid base64 response", cancellationToken).ConfigureAwait(false);
                return;
            }

            string decoded = Encoding.UTF8.GetString(payload);
            string[] parts = decoded.Split('\0');
            string authcid = parts.Length >= 2 ? parts[1] : string.Empty;
            string password = parts.Length >= 3 ? parts[2] : string.Empty;
            await FinishAuthenticateAsync(command, authcid, password, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (mechanism == "LOGIN")
        {
            string username;
            if (initialResponse is not null)
            {
                username = DecodeSaslText(initialResponse);
            }
            else
            {
                await WriteLineAsync("+ VXNlcm5hbWU6", cancellationToken).ConfigureAwait(false);
                username = DecodeSaslText(await ReadContinuationLineAsync(cancellationToken).ConfigureAwait(false));
            }

            await WriteLineAsync("+ UGFzc3dvcmQ6", cancellationToken).ConfigureAwait(false);
            string password = DecodeSaslText(await ReadContinuationLineAsync(cancellationToken).ConfigureAwait(false));
            await FinishAuthenticateAsync(command, username, password, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteLineAsync(command.Tag + " NO Unsupported authentication mechanism", cancellationToken).ConfigureAwait(false);
    }

    private static string DecodeSaslText(string base64)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    private async Task<string> ReadContinuationLineAsync(CancellationToken cancellationToken)
    {
        string? line = await _connection.ReadLineAsync(MaximumLineLength, cancellationToken).ConfigureAwait(false);
        if (line is null)
        {
            throw new EndOfStreamException("The connection closed during authentication.");
        }

        return line.Trim();
    }

    private async Task FinishAuthenticateAsync(
        ImapCommand command,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        Account? account = await ResolveAccountAsync(username, password, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            await WriteLineAsync(command.Tag + " NO [AUTHENTICATIONFAILED] Authentication failed", cancellationToken).ConfigureAwait(false);
            return;
        }

        CompleteAuthentication(account);
        await WriteLineAsync(command.Tag + " OK [CAPABILITY " + Capabilities + "] Logged in", cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HandleStartTlsAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!_startTlsAvailable || _connection.IsEncrypted)
        {
            await WriteLineAsync(command.Tag + " BAD STARTTLS not available", cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (_state != SessionState.NotAuthenticated)
        {
            await WriteLineAsync(command.Tag + " BAD STARTTLS not permitted in this state", cancellationToken).ConfigureAwait(false);
            return false;
        }

        await WriteLineAsync(command.Tag + " OK Begin TLS negotiation now", cancellationToken).ConfigureAwait(false);
        try
        {
            await _connection.UpgradeToTlsAsync(_tlsContextFactory, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or InvalidOperationException)
        {
            MailBridgeLog.Warn("Imap", "STARTTLS handshake failed: " + ex.Message);
            return true;
        }
    }

    private async Task HandleListAsync(ImapCommand command, CancellationToken cancellationToken, bool lsub)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (command.Arguments.Count < 2)
        {
            throw new ImapSyntaxException(command.Name + " requires a reference and a pattern.", command.Tag);
        }

        List<Folder> folders = await LoadFoldersAsync(cancellationToken).ConfigureAwait(false);
        string delimiter = DetectDelimiter(folders);
        string reference = DecodeMailboxName(command.Arguments[0].Text);
        string pattern = DecodeMailboxName(command.Arguments[1].Text);

        if (pattern.Length == 0 && reference.Length == 0)
        {
            await WriteLineAsync(
                "* " + (lsub ? "LSUB" : "LIST") + " (\\Noselect) " + ImapOutput.Quote(delimiter) + " \"\"",
                cancellationToken).ConfigureAwait(false);
            await WriteLineAsync(command.Tag + " OK " + command.Name + " completed", cancellationToken).ConfigureAwait(false);
            return;
        }

        string combined = CombinePattern(reference, pattern, delimiter);
        foreach (Folder folder in folders)
        {
            if (lsub && _account is not null && _subscriptions.IsUnsubscribed(_account.Id, folder.FullName))
            {
                continue;
            }

            if (!MatchesPattern(combined, folder.FullName, delimiter))
            {
                continue;
            }

            await WriteListLineAsync(lsub ? "LSUB" : "LIST", folder, folders, delimiter, cancellationToken).ConfigureAwait(false);
        }

        await WriteLineAsync(command.Tag + " OK " + command.Name + " completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleStatusAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (command.Arguments.Count < 2)
        {
            throw new ImapSyntaxException("STATUS requires a mailbox and an item list.", command.Tag);
        }

        string name = NormalizeMailboxName(DecodeMailboxName(command.Arguments[0].Text));
        List<string> items = ParseParenthesizedList(command.Arguments, 1, allowBare: true);
        if (items.Count == 0)
        {
            throw new ImapSyntaxException("STATUS requires at least one status item.", command.Tag);
        }

        Folder? folder = await FindFolderAsync(name, cancellationToken).ConfigureAwait(false);
        if (folder is null)
        {
            await WriteLineAsync(command.Tag + " NO [NONEXISTENT] No such mailbox", cancellationToken).ConfigureAwait(false);
            return;
        }

        int messages = await _store.CountMessagesAsync(folder.Id, cancellationToken).ConfigureAwait(false);
        int unseen = await _store.CountUnreadMessagesAsync(folder.Id, cancellationToken).ConfigureAwait(false);
        uint uidValidity = folder.UidValidity == 0 ? 1 : folder.UidValidity;
        uint uidNext = folder.UidNext == 0 ? 1 : folder.UidNext;

        StringBuilder response = new();
        response.Append("* STATUS ").Append(ImapOutput.Quote(ModifiedUtf7.Encode(folder.FullName))).Append(" (");
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                response.Append(' ');
            }

            string item = items[i].ToUpperInvariant();
            response.Append(item).Append(' ');
            switch (item)
            {
                case "MESSAGES":
                    response.Append(messages.ToString(CultureInfo.InvariantCulture));
                    break;
                case "RECENT":
                    response.Append('0');
                    break;
                case "UIDNEXT":
                    response.Append(uidNext.ToString(CultureInfo.InvariantCulture));
                    break;
                case "UIDVALIDITY":
                    response.Append(uidValidity.ToString(CultureInfo.InvariantCulture));
                    break;
                case "UNSEEN":
                    response.Append(unseen.ToString(CultureInfo.InvariantCulture));
                    break;
                default:
                    throw new ImapSyntaxException("Unsupported STATUS item '" + items[i] + "'.", command.Tag);
            }
        }

        response.Append(')');
        await WriteLineAsync(response.ToString(), cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(command.Tag + " OK STATUS completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleNamespaceAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        List<Folder> folders = await LoadFoldersAsync(cancellationToken).ConfigureAwait(false);
        string delimiter = DetectDelimiter(folders);
        await WriteLineAsync(
            "* NAMESPACE ((\"\" " + ImapOutput.Quote(delimiter) + ")) NIL NIL",
            cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(command.Tag + " OK NAMESPACE completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSelectAsync(ImapCommand command, bool readOnly, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (command.Arguments.Count < 1)
        {
            throw new ImapSyntaxException(command.Name + " requires a mailbox name.", command.Tag);
        }

        string name = NormalizeMailboxName(DecodeMailboxName(command.Arguments[0].Text));
        List<Folder> folders = await LoadFoldersAsync(cancellationToken).ConfigureAwait(false);
        Folder? folder = FindFolder(folders, name);
        if (folder is null)
        {
            await WriteLineAsync(command.Tag + " NO [NONEXISTENT] No such mailbox", cancellationToken).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<Message> stored = await _store.ListMessagesAsync(folder.Id, cancellationToken).ConfigureAwait(false);
        List<Message> messages = [];
        foreach (Message message in stored)
        {
            if (!message.IsLocallyDeleted)
            {
                messages.Add(message);
            }
        }

        ImapSelectedMailbox selected = new(folder, messages, readOnly);
        _selected = selected;
        _state = SessionState.Selected;

        await WriteLineAsync(
            "* " + selected.Messages.Count.ToString(CultureInfo.InvariantCulture) + " EXISTS",
            cancellationToken).ConfigureAwait(false);
        await WriteLineAsync("* 0 RECENT", cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(
            "* FLAGS (" + string.Join(' ', ImapSelectedMailbox.StandardFlags) + ")",
            cancellationToken).ConfigureAwait(false);
        string permanentFlags = readOnly ? "()" : "(\\Answered \\Flagged \\Deleted \\Seen \\Draft \\*)";
        await WriteLineAsync("* OK [PERMANENTFLAGS " + permanentFlags + "] Flags permitted", cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(
            "* OK [UIDVALIDITY " + selected.UidValidity.ToString(CultureInfo.InvariantCulture) + "] UIDs valid",
            cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(
            "* OK [UIDNEXT " + selected.UidNext.ToString(CultureInfo.InvariantCulture) + "] Predicted next UID",
            cancellationToken).ConfigureAwait(false);
        string delimiter = DetectDelimiter(folders);
        foreach (Folder listed in folders)
        {
            await WriteListLineAsync("LIST", listed, folders, delimiter, cancellationToken).ConfigureAwait(false);
        }

        string mode = readOnly ? "[READ-ONLY]" : "[READ-WRITE]";
        await WriteLineAsync(
            command.Tag + " OK " + mode + " " + command.Name + " completed",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCreateAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (_account is null)
        {
            throw new ImapSyntaxException("No authenticated account.", command.Tag);
        }

        if (command.Arguments.Count < 1)
        {
            throw new ImapSyntaxException("CREATE requires a mailbox name.", command.Tag);
        }

        string requested = NormalizeMailboxName(DecodeMailboxName(command.Arguments[0].Text));
        if (requested.Length == 0)
        {
            await WriteLineAsync(command.Tag + " NO [CANNOT] Invalid mailbox name", cancellationToken).ConfigureAwait(false);
            return;
        }

        List<Folder> folders = await LoadFoldersAsync(cancellationToken).ConfigureAwait(false);
        string delimiter = DetectDelimiter(folders);
        if (FindFolder(folders, requested) is not null)
        {
            await WriteLineAsync(command.Tag + " NO [ALREADYEXISTS] Mailbox already exists", cancellationToken).ConfigureAwait(false);
            return;
        }

        int lastSeparator = requested.LastIndexOf(delimiter, StringComparison.Ordinal);
        string displayName = lastSeparator >= 0 ? requested[(lastSeparator + delimiter.Length)..] : requested;
        Guid? parentId = null;
        if (lastSeparator > 0)
        {
            Folder? parent = FindFolder(folders, requested[..lastSeparator]);
            parentId = parent?.Id;
        }

        Guid id = Guid.NewGuid();
        Folder folder = new(
            id,
            _account.Id,
            "local:" + id.ToString("N"),
            displayName,
            requested,
            "USER_DEFINED",
            [],
            false,
            false,
            false,
            parentId,
            1,
            1);
        await _store.UpsertFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(command.Tag + " OK CREATE completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleDeleteAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (_selected is { ReadOnly: true })
        {
            await WriteLineAsync(command.Tag + " NO [READ-ONLY] Mailbox is read-only", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Arguments.Count < 1)
        {
            throw new ImapSyntaxException("DELETE requires a mailbox name.", command.Tag);
        }

        List<Folder> folders = await LoadFoldersAsync(cancellationToken).ConfigureAwait(false);
        string name = NormalizeMailboxName(DecodeMailboxName(command.Arguments[0].Text));
        Folder? folder = FindFolder(folders, name);
        if (folder is null)
        {
            await WriteLineAsync(command.Tag + " NO [NONEXISTENT] No such mailbox", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(folder.FullName, "INBOX", StringComparison.OrdinalIgnoreCase))
        {
            await WriteLineAsync(command.Tag + " NO [CANNOT] Cannot delete INBOX", cancellationToken).ConfigureAwait(false);
            return;
        }

        List<string> flags = [.. folder.Flags];
        if (!flags.Contains(FolderDeletedFlag, StringComparer.OrdinalIgnoreCase))
        {
            flags.Add(FolderDeletedFlag);
        }

        await _store.UpsertFolderAsync(folder with { Flags = flags }, cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(command.Tag + " OK DELETE completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRenameAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (command.Arguments.Count < 2)
        {
            throw new ImapSyntaxException("RENAME requires an old and a new mailbox name.", command.Tag);
        }

        List<Folder> folders = await LoadFoldersAsync(cancellationToken).ConfigureAwait(false);
        string delimiter = DetectDelimiter(folders);
        string oldName = NormalizeMailboxName(DecodeMailboxName(command.Arguments[0].Text));
        string newName = NormalizeMailboxName(DecodeMailboxName(command.Arguments[1].Text));
        Folder? existing = FindFolder(folders, oldName);
        if (existing is null)
        {
            await WriteLineAsync(command.Tag + " NO [NONEXISTENT] No such mailbox", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(existing.FullName, "INBOX", StringComparison.OrdinalIgnoreCase))
        {
            await WriteLineAsync(command.Tag + " NO [CANNOT] Cannot rename INBOX", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (FindFolder(folders, newName) is not null)
        {
            await WriteLineAsync(command.Tag + " NO [ALREADYEXISTS] Mailbox already exists", cancellationToken).ConfigureAwait(false);
            return;
        }

        List<Folder> updates = [];
        foreach (Folder folder in folders)
        {
            if (string.Equals(folder.FullName, existing.FullName, StringComparison.Ordinal))
            {
                int lastSeparator = newName.LastIndexOf(delimiter, StringComparison.Ordinal);
                string displayName = lastSeparator >= 0 ? newName[(lastSeparator + delimiter.Length)..] : newName;
                updates.Add(folder with { FullName = newName, Name = displayName });
            }
            else if (folder.FullName.StartsWith(existing.FullName + delimiter, StringComparison.Ordinal))
            {
                updates.Add(folder with
                {
                    FullName = newName + folder.FullName[existing.FullName.Length..],
                    Name = folder.Name,
                });
            }
        }

        foreach (Folder update in updates)
        {
            await _store.UpsertFolderAsync(update, cancellationToken).ConfigureAwait(false);
        }

        await WriteLineAsync(command.Tag + " OK RENAME completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSubscribeAsync(ImapCommand command, bool subscribe, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (_account is null)
        {
            throw new ImapSyntaxException("No authenticated account.", command.Tag);
        }

        if (command.Arguments.Count < 1)
        {
            throw new ImapSyntaxException(command.Name + " requires a mailbox name.", command.Tag);
        }

        string name = NormalizeMailboxName(DecodeMailboxName(command.Arguments[0].Text));
        Folder? folder = await FindFolderAsync(name, cancellationToken).ConfigureAwait(false);
        if (folder is null)
        {
            await WriteLineAsync(command.Tag + " NO [NONEXISTENT] No such mailbox", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (subscribe)
        {
            _subscriptions.Subscribe(_account.Id, folder.FullName);
        }
        else
        {
            _subscriptions.Unsubscribe(_account.Id, folder.FullName);
        }

        await WriteLineAsync(command.Tag + " OK " + command.Name + " completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleAppendAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (_account is null)
        {
            throw new ImapSyntaxException("No authenticated account.", command.Tag);
        }

        if (_selected is { ReadOnly: true })
        {
            await WriteLineAsync(command.Tag + " NO [READ-ONLY] Mailbox is read-only", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Arguments.Count < 2)
        {
            throw new ImapSyntaxException("APPEND requires a mailbox and a message literal.", command.Tag);
        }

        int index = 0;
        string mailboxName = NormalizeMailboxName(DecodeMailboxName(command.Arguments[index++].Text));
        List<string> flags = [];
        if (index < command.Arguments.Count && command.Arguments[index].IsListStart)
        {
            index++;
            while (index < command.Arguments.Count && !command.Arguments[index].IsListEnd)
            {
                flags.Add(command.Arguments[index].Text);
                index++;
            }

            if (index < command.Arguments.Count && command.Arguments[index].IsListEnd)
            {
                index++;
            }
        }

        string? dateText = null;
        if (index < command.Arguments.Count - 1)
        {
            ImapArgument dateArgument = command.Arguments[index++];
            if (!dateArgument.IsStringLike)
            {
                throw new ImapSyntaxException("APPEND date-time must be a quoted string.", command.Tag);
            }

            dateText = dateArgument.Text;
        }

        if (index != command.Arguments.Count - 1)
        {
            throw new ImapSyntaxException("APPEND requires exactly one message literal.", command.Tag);
        }

        ImapArgument messageArgument = command.Arguments[index];
        if (messageArgument.Kind != ImapArgumentKind.Literal)
        {
            throw new ImapSyntaxException("APPEND message must be a literal.", command.Tag);
        }

        byte[] content = messageArgument.Bytes;
        DateTimeOffset internalDate = DateTimeOffset.UtcNow;
        if (dateText is not null && !TryParseAppendDate(dateText, out internalDate))
        {
            throw new ImapSyntaxException("Invalid APPEND date-time.", command.Tag);
        }

        Folder? destination = await FindFolderAsync(mailboxName, cancellationToken).ConfigureAwait(false);
        if (destination is null)
        {
            await WriteLineAsync(command.Tag + " NO [TRYCREATE] No such mailbox", cancellationToken).ConfigureAwait(false);
            return;
        }

        MimeMessage parsed;
        try
        {
            parsed = MimeMessage.Load(new MemoryStream(content, writable: false));
        }
        catch (Exception ex) when (ex is FormatException or ParseException or IOException or ArgumentException or InvalidOperationException)
        {
            await WriteLineAsync(command.Tag + " NO [CANNOT] Message could not be parsed", cancellationToken).ConfigureAwait(false);
            return;
        }

        using (parsed)
        {
            bool isSentFolder = string.Equals(destination.Type, "SENT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(destination.Name, "Sent", StringComparison.OrdinalIgnoreCase);
            if (isSentFolder)
            {
                OutgoingMessage? submission = await FindRecentSubmissionAsync(parsed.MessageId, cancellationToken).ConfigureAwait(false);
                if (submission is not null && submission.State == OutgoingState.Submitted)
                {
                    // The provider already holds its own copy of this sent message and the synchronisation
                    // brings it in, so keeping this copy as well would list the message twice. While the
                    // submission is still in flight the copy is stored here instead, so the client sees the
                    // message at once, and the queue hands it the provider's identifier once accepted.
                    MailBridgeLog.Info(
                        "Imap",
                        "Accepted an APPEND of a message this bridge already submitted; the provider's copy is synchronised instead.");
                    await WriteLineAsync(command.Tag + " OK APPEND completed", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            string contentHash = await _blobs.WriteAsync(_account.Id, content, cancellationToken).ConfigureAwait(false);
            uint uid = await _store.AllocateUidAsync(destination.Id, cancellationToken).ConfigureAwait(false);
            if (uid == 0)
            {
                uid = 1;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool seen = flags.Any(static flag => string.Equals(flag, "\\Seen", StringComparison.OrdinalIgnoreCase));
            bool flagged = flags.Any(static flag => string.Equals(flag, "\\Flagged", StringComparison.OrdinalIgnoreCase));
            (string envelopeJson, string bodyStructureJson) = ImapMimeMetadata.Build(parsed, internalDate);
            DateTimeOffset dateUtc = parsed.Date == default || parsed.Date == DateTimeOffset.MinValue ? internalDate : parsed.Date;
            string messageId = parsed.MessageId ?? string.Empty;
            Message message = new(
                Guid.NewGuid(),
                _account.Id,
                destination.Id,
                "append." + uid.ToString(CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N"),
                uid,
                parsed.Subject ?? string.Empty,
                AddressFromList(parsed.From),
                AddressList(parsed.To),
                AddressList(parsed.Cc),
                AddressList(parsed.Bcc),
                AddressFromList(parsed.ReplyTo),
                messageId,
                dateUtc,
                internalDate,
                content.LongLength,
                seen,
                flagged,
                seen,
                flagged,
                IngestState.Complete,
                MessageFidelity.OriginalMime,
                contentHash,
                envelopeJson,
                bodyStructureJson,
                false,
                now,
                now);
            Message stored = await _store.UpsertMessageAsync(message, cancellationToken).ConfigureAwait(false);
            uint assignedUid = stored.LocalUid == 0 ? uid : stored.LocalUid;
            uint uidValidity = destination.UidValidity == 0 ? 1 : destination.UidValidity;

            if (_selected is not null && _selected.Folder.Id == destination.Id)
            {
                AddSessionFlags(_selected, stored, flags);
                _selected.Messages.Add(stored);
                _selected.UidNext = Math.Max(_selected.UidNext, assignedUid + 1);
                await WriteLineAsync(
                    "* " + _selected.Messages.Count.ToString(CultureInfo.InvariantCulture) + " EXISTS",
                    cancellationToken).ConfigureAwait(false);
            }

            await WriteLineAsync(
                command.Tag + " OK [APPENDUID " + uidValidity.ToString(CultureInfo.InvariantCulture) + " "
                + assignedUid.ToString(CultureInfo.InvariantCulture) + "] APPEND completed",
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Finds a recent outgoing message of this account that carries the given Message-ID.</summary>
    /// <param name="messageId">The Message-ID header of the appended message.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The matching outgoing message, or null when there is none.</returns>
    private async Task<OutgoingMessage?> FindRecentSubmissionAsync(string? messageId, CancellationToken cancellationToken)
    {
        string normalized = NormalizeMessageId(messageId);
        Account? account = _account;
        if (normalized.Length == 0 || account is null)
        {
            return null;
        }

        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        IReadOnlyList<OutgoingMessage> recent = await _store.ListOutgoingAsync(null, 50, cancellationToken).ConfigureAwait(false);
        foreach (OutgoingMessage outgoing in recent)
        {
            if (outgoing.AccountId != account.Id || outgoing.CreatedUtc < cutoff)
            {
                continue;
            }

            if (outgoing.State is not (OutgoingState.Pending
                or OutgoingState.Processing
                or OutgoingState.RetryScheduled
                or OutgoingState.Submitted))
            {
                continue;
            }

            try
            {
                await using Stream content = await _store.OpenOutgoingContentAsync(outgoing, cancellationToken).ConfigureAwait(false);
                using MimeMessage candidate = await MimeMessage.LoadAsync(content, cancellationToken).ConfigureAwait(false);
                if (string.Equals(NormalizeMessageId(candidate.MessageId), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return outgoing;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MailBridgeLog.Warn("Imap", "An outgoing message could not be read while checking an APPEND for a duplicate: " + ex.Message);
            }
        }

        return null;
    }

    private static string NormalizeMessageId(string? messageId)
    {
        return (messageId ?? string.Empty).Trim().Trim('<', '>');
    }

    private static void AddSessionFlags(ImapSelectedMailbox selected, Message message, IReadOnlyList<string> flags)    {
        foreach (string raw in flags)
        {
            string flag = raw.Trim();
            if (string.Equals(flag, "\\Deleted", StringComparison.OrdinalIgnoreCase))
            {
                selected.Deleted.Add(message.Id);
            }
            else if (string.Equals(flag, "\\Answered", StringComparison.OrdinalIgnoreCase))
            {
                selected.Answered.Add(message.Id);
            }
            else if (string.Equals(flag, "\\Draft", StringComparison.OrdinalIgnoreCase))
            {
                selected.Draft.Add(message.Id);
            }
            else if (flag.Length > 0 && !flag.StartsWith('\\'))
            {
                if (!selected.Keywords.TryGetValue(message.Id, out HashSet<string>? set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    selected.Keywords[message.Id] = set;
                }

                set.Add(flag);
            }
        }
    }

    private static bool TryParseAppendDate(string text, out DateTimeOffset value)
    {
        value = default;
        string trimmed = text.Trim();
        string[] formats = ["d-MMM-yyyy HH:mm:ss", "dd-MMM-yyyy HH:mm:ss"];
        int lastSpace = trimmed.LastIndexOf(' ');
        if (lastSpace < 0)
        {
            return false;
        }

        string datePart = trimmed[..lastSpace];
        string zonePart = trimmed[(lastSpace + 1)..];
        if (!DateTime.TryParseExact(
                datePart,
                formats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out DateTime local))
        {
            return false;
        }

        TimeSpan offset = TimeSpan.Zero;
        if (zonePart.Length > 0)
        {
            if (zonePart.Length != 5 || (zonePart[0] != '+' && zonePart[0] != '-'))
            {
                return false;
            }

            if (!int.TryParse(zonePart.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int hours)
                || !int.TryParse(zonePart.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)
                || hours > 23
                || minutes > 59)
            {
                return false;
            }

            offset = new TimeSpan(hours, minutes, 0);
            if (zonePart[0] == '-')
            {
                offset = -offset;
            }
        }

        value = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset);
        return true;
    }

    private async Task HandleFetchAsync(
        ImapCommand command,
        IReadOnlyList<ImapArgument> arguments,
        bool uidCommand,
        CancellationToken cancellationToken)
    {
        if (!await RequireSelectedAsync(command, cancellationToken).ConfigureAwait(false) || _selected is null)
        {
            return;
        }

        await ImapFetchExecutor.ExecuteAsync(
            _store,
            _blobs,
            _connection,
            _selected,
            command,
            arguments,
            uidCommand,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleStoreAsync(
        ImapCommand command,
        IReadOnlyList<ImapArgument> arguments,
        bool uidCommand,
        CancellationToken cancellationToken)
    {
        if (!await RequireSelectedAsync(command, cancellationToken).ConfigureAwait(false) || _selected is null)
        {
            return;
        }

        ImapSelectedMailbox selected = _selected;
        if (selected.ReadOnly)
        {
            await WriteLineAsync(command.Tag + " NO [READ-ONLY] Mailbox is read-only", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (arguments.Count < 3)
        {
            throw new ImapSyntaxException("STORE requires a sequence set, an item and a flag list.", command.Tag);
        }

        ImapSequenceSet set = ImapSequenceSet.Parse(arguments[0].Text);
        string item = arguments[1].Text.ToUpperInvariant();
        bool silent = item.EndsWith(".SILENT", StringComparison.Ordinal);
        if (silent)
        {
            item = item[..^".SILENT".Length];
        }

        if (item is not ("FLAGS" or "+FLAGS" or "-FLAGS"))
        {
            throw new ImapSyntaxException("Unsupported STORE item '" + arguments[1].Text + "'.", command.Tag);
        }

        List<string> flags = ParseParenthesizedList(arguments, 2, allowBare: true);
        uint maxUid = selected.Messages.Count == 0 ? 0 : selected.Messages.Max(static message => message.LocalUid);
        List<int> responseSequences = [];
        for (int index = 0; index < selected.Messages.Count; index++)
        {
            Message message = selected.Messages[index];
            bool matches = uidCommand
                ? set.Contains(message.LocalUid, maxUid)
                : set.Contains((uint)(index + 1), (uint)selected.Messages.Count);
            if (!matches)
            {
                continue;
            }

            Message? updated = selected.ApplyStore(message, item, flags, out _, out _);
            if (updated is not null)
            {
                await _store.UpdateMessageAsync(updated, cancellationToken).ConfigureAwait(false);
                selected.Messages[index] = updated;
                message = updated;
            }

            if (!silent)
            {
                responseSequences.Add(index);
                string prefix = uidCommand
                    ? "UID " + message.LocalUid.ToString(CultureInfo.InvariantCulture) + " "
                    : string.Empty;
                await WriteLineAsync(
                    "* " + (index + 1).ToString(CultureInfo.InvariantCulture) + " FETCH ("
                    + prefix + "FLAGS " + selected.FormatFlags(message) + ")",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        await WriteLineAsync(
            command.Tag + " OK " + (uidCommand ? "UID " : string.Empty) + "STORE completed",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSearchAsync(
        ImapCommand command,
        IReadOnlyList<ImapArgument> arguments,
        bool uidCommand,
        CancellationToken cancellationToken)
    {
        if (!await RequireSelectedAsync(command, cancellationToken).ConfigureAwait(false) || _selected is null)
        {
            return;
        }

        List<ImapArgument> criteria = [.. arguments];
        if (criteria.Count >= 2
            && criteria[0].Kind == ImapArgumentKind.Atom
            && string.Equals(criteria[0].Text, "CHARSET", StringComparison.OrdinalIgnoreCase))
        {
            string charset = criteria[1].Text.ToUpperInvariant();
            if (charset is not ("UTF-8" or "US-ASCII" or "ASCII"))
            {
                await WriteLineAsync(command.Tag + " NO [BADCHARSET (UTF-8 US-ASCII)] Unsupported charset", cancellationToken).ConfigureAwait(false);
                return;
            }

            criteria.RemoveRange(0, 2);
        }

        List<Message> matches = ImapSearch.Match(_selected, criteria);
        Dictionary<Guid, int> positions = new();
        for (int i = 0; i < _selected.Messages.Count; i++)
        {
            positions[_selected.Messages[i].Id] = i;
        }

        StringBuilder response = new("* SEARCH");
        foreach (Message message in matches)
        {
            uint number = uidCommand
                ? message.LocalUid
                : (uint)((positions.TryGetValue(message.Id, out int position) ? position : 0) + 1);
            response.Append(' ').Append(number.ToString(CultureInfo.InvariantCulture));
        }

        await WriteLineAsync(response.ToString(), cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(
            command.Tag + " OK " + (uidCommand ? "UID " : string.Empty) + "SEARCH completed",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCopyOrMoveAsync(
        ImapCommand command,
        IReadOnlyList<ImapArgument> arguments,
        bool uidCommand,
        bool move,
        CancellationToken cancellationToken)
    {
        if (!await RequireSelectedAsync(command, cancellationToken).ConfigureAwait(false) || _selected is null)
        {
            return;
        }

        ImapSelectedMailbox selected = _selected;
        if (selected.ReadOnly)
        {
            await WriteLineAsync(command.Tag + " NO [READ-ONLY] Mailbox is read-only", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (arguments.Count < 2)
        {
            throw new ImapSyntaxException(command.Name + " requires a sequence set and a mailbox.", command.Tag);
        }

        ImapSequenceSet set = ImapSequenceSet.Parse(arguments[0].Text);
        string destinationName = NormalizeMailboxName(DecodeMailboxName(arguments[1].Text));
        Folder? destination = await FindFolderAsync(destinationName, cancellationToken).ConfigureAwait(false);
        if (destination is null)
        {
            await WriteLineAsync(command.Tag + " NO [TRYCREATE] No such mailbox", cancellationToken).ConfigureAwait(false);
            return;
        }

        uint maxUid = selected.Messages.Count == 0 ? 0 : selected.Messages.Max(static message => message.LocalUid);
        List<(int Index, Message Message)> sources = [];
        for (int index = 0; index < selected.Messages.Count; index++)
        {
            Message message = selected.Messages[index];
            bool matches = uidCommand
                ? set.Contains(message.LocalUid, maxUid)
                : set.Contains((uint)(index + 1), (uint)selected.Messages.Count);
            if (matches)
            {
                sources.Add((index, message));
            }
        }

        List<uint> sourceUids = [];
        List<uint> destinationUids = [];
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach ((int index, Message source) in sources)
        {
            _ = index;
            uint newUid = await _store.AllocateUidAsync(destination.Id, cancellationToken).ConfigureAwait(false);
            if (newUid == 0)
            {
                newUid = 1;
            }

            Message copy = source with
            {
                Id = Guid.NewGuid(),
                FolderId = destination.Id,
                ProviderMessageId = "copy." + newUid.ToString(CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N"),
                LocalUid = newUid,
                IsLocallyDeleted = false,
                FirstSeenUtc = now,
                LastSeenUtc = now,
            };
            Message stored = await _store.UpsertMessageAsync(copy, cancellationToken).ConfigureAwait(false);
            uint storedUid = stored.LocalUid == 0 ? newUid : stored.LocalUid;
            sourceUids.Add(source.LocalUid);
            destinationUids.Add(storedUid);

            if (destination.Id == selected.Folder.Id)
            {
                selected.Messages.Add(stored);
                selected.UidNext = Math.Max(selected.UidNext, storedUid + 1);
            }
        }

        if (sources.Count == 0)
        {
            await WriteLineAsync(
                command.Tag + " OK " + (uidCommand ? "UID " : string.Empty) + (move ? "MOVE" : "COPY") + " completed",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        uint destinationUidValidity = destination.UidValidity == 0 ? 1 : destination.UidValidity;
        string copyUid = "COPYUID " + destinationUidValidity.ToString(CultureInfo.InvariantCulture) + " "
            + ImapSequenceSet.Format(sourceUids) + " " + ImapSequenceSet.Format(destinationUids);

        if (!move)
        {
            if (destination.Id == selected.Folder.Id)
            {
                await WriteLineAsync(
                    "* " + selected.Messages.Count.ToString(CultureInfo.InvariantCulture) + " EXISTS",
                    cancellationToken).ConfigureAwait(false);
            }

            await WriteLineAsync(
                command.Tag + " OK [" + copyUid + "] " + (uidCommand ? "UID " : string.Empty) + "COPY completed",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        List<(int Index, Message Message)> removed = [];
        foreach ((int index, Message source) in sources)
        {
            Message tombstone = source with { IsLocallyDeleted = true };
            await _store.UpdateMessageAsync(tombstone, cancellationToken).ConfigureAwait(false);
            removed.Add((index, source));
        }

        await WriteLineAsync("* OK [" + copyUid + "]", cancellationToken).ConfigureAwait(false);
        removed.Sort(static (left, right) => right.Index.CompareTo(left.Index));
        foreach ((int index, Message source) in removed)
        {
            if (index < selected.Messages.Count)
            {
                selected.Messages.RemoveAt(index);
            }

            selected.Deleted.Remove(source.Id);
            selected.Answered.Remove(source.Id);
            selected.Draft.Remove(source.Id);
            selected.Keywords.Remove(source.Id);
            await WriteLineAsync(
                "* " + (index + 1).ToString(CultureInfo.InvariantCulture) + " EXPUNGE",
                cancellationToken).ConfigureAwait(false);
        }

        await WriteLineAsync(
            command.Tag + " OK " + (uidCommand ? "UID " : string.Empty) + "MOVE completed",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleExpungeAsync(
        ImapCommand command,
        IReadOnlyList<ImapArgument> arguments,
        bool uidCommand,
        CancellationToken cancellationToken)
    {
        if (!await RequireSelectedAsync(command, cancellationToken).ConfigureAwait(false) || _selected is null)
        {
            return;
        }

        ImapSelectedMailbox selected = _selected;
        if (selected.ReadOnly)
        {
            await WriteLineAsync(command.Tag + " NO [READ-ONLY] Mailbox is read-only", cancellationToken).ConfigureAwait(false);
            return;
        }

        ImapSequenceSet? uidSet = null;
        if (uidCommand)
        {
            if (arguments.Count < 1)
            {
                throw new ImapSyntaxException("UID EXPUNGE requires a UID set.", command.Tag);
            }

            uidSet = ImapSequenceSet.Parse(arguments[0].Text);
        }

        uint maxUid = selected.Messages.Count == 0 ? 0 : selected.Messages.Max(static message => message.LocalUid);
        List<(int Index, Message Message)> candidates = [];
        for (int index = 0; index < selected.Messages.Count; index++)
        {
            Message message = selected.Messages[index];
            if (!selected.Deleted.Contains(message.Id))
            {
                continue;
            }

            if (uidSet is not null && !uidSet.Contains(message.LocalUid, maxUid))
            {
                continue;
            }

            candidates.Add((index, message));
        }

        await ExpungeAsync(selected, candidates, emit: true, cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(
            command.Tag + " OK " + (uidCommand ? "UID " : string.Empty) + "EXPUNGE completed",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ExpungeAsync(
        ImapSelectedMailbox selected,
        List<(int Index, Message Message)> candidates,
        bool emit,
        CancellationToken cancellationToken)
    {
        candidates.Sort(static (left, right) => right.Index.CompareTo(left.Index));
        foreach ((int index, Message message) in candidates)
        {
            Message tombstone = message with { IsLocallyDeleted = true };
            await _store.UpdateMessageAsync(tombstone, cancellationToken).ConfigureAwait(false);
            if (index < selected.Messages.Count)
            {
                selected.Messages.RemoveAt(index);
            }

            selected.Deleted.Remove(message.Id);
            selected.Answered.Remove(message.Id);
            selected.Draft.Remove(message.Id);
            selected.Keywords.Remove(message.Id);
            if (emit)
            {
                await WriteLineAsync(
                    "* " + (index + 1).ToString(CultureInfo.InvariantCulture) + " EXPUNGE",
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleCloseAsync(ImapCommand command, bool cancel, CancellationToken cancellationToken)
    {
        if (!await RequireSelectedAsync(command, cancellationToken).ConfigureAwait(false) || _selected is null)
        {
            return;
        }

        ImapSelectedMailbox selected = _selected;
        if (!cancel && !selected.ReadOnly)
        {
            List<(int Index, Message Message)> candidates = [];
            for (int index = 0; index < selected.Messages.Count; index++)
            {
                if (selected.Deleted.Contains(selected.Messages[index].Id))
                {
                    candidates.Add((index, selected.Messages[index]));
                }
            }

            await ExpungeAsync(selected, candidates, emit: false, cancellationToken).ConfigureAwait(false);
        }

        _selected = null;
        _state = SessionState.Authenticated;
        await WriteLineAsync(
            command.Tag + " OK " + (cancel ? "UNSELECT" : "CLOSE") + " completed",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleNoopAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (_selected is not null)
        {
            await RefreshSelectedMailboxAsync(cancellationToken).ConfigureAwait(false);
        }

        await WriteLineAsync(command.Tag + " OK NOOP completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCheckAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!await RequireSelectedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await RefreshSelectedMailboxAsync(cancellationToken).ConfigureAwait(false);
        await WriteLineAsync(command.Tag + " OK CHECK completed", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleUidAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (command.Arguments.Count < 1)
        {
            throw new ImapSyntaxException("UID requires a subcommand.", command.Tag);
        }

        string subcommand = command.Arguments[0].Text.ToUpperInvariant();
        List<ImapArgument> arguments = [];
        for (int i = 1; i < command.Arguments.Count; i++)
        {
            arguments.Add(command.Arguments[i]);
        }

        switch (subcommand)
        {
            case "FETCH":
                await HandleFetchAsync(command, arguments, uidCommand: true, cancellationToken).ConfigureAwait(false);
                break;
            case "STORE":
                await HandleStoreAsync(command, arguments, uidCommand: true, cancellationToken).ConfigureAwait(false);
                break;
            case "SEARCH":
                await HandleSearchAsync(command, arguments, uidCommand: true, cancellationToken).ConfigureAwait(false);
                break;
            case "COPY":
                await HandleCopyOrMoveAsync(command, arguments, uidCommand: true, move: false, cancellationToken).ConfigureAwait(false);
                break;
            case "MOVE":
                await HandleCopyOrMoveAsync(command, arguments, uidCommand: true, move: true, cancellationToken).ConfigureAwait(false);
                break;
            case "EXPUNGE":
                await HandleExpungeAsync(command, arguments, uidCommand: true, cancellationToken).ConfigureAwait(false);
                break;
            default:
                await WriteLineAsync(command.Tag + " BAD Unknown UID subcommand", cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleIdleAsync(ImapCommand command, CancellationToken cancellationToken)
    {
        if (!await RequireAuthenticatedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (command.Arguments.Count > 0)
        {
            throw new ImapSyntaxException("IDLE takes no arguments.", command.Tag);
        }

        await WriteLineAsync("+ idling", cancellationToken).ConfigureAwait(false);

        // While the client idles, the selected mailbox is polled so new mail stored by the synchronisation
        // worker is announced with an untagged EXISTS response; otherwise the client only sees it when it
        // next re-selects the folder.
        Task<string?> readTask = _connection.ReadLineAsync(MaximumLineLength, cancellationToken);
        while (true)
        {
            Task finished = await Task.WhenAny(readTask, Task.Delay(IdlePollInterval, cancellationToken)).ConfigureAwait(false);
            if (ReferenceEquals(finished, readTask))
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await RefreshSelectedMailboxAsync(cancellationToken).ConfigureAwait(false);
        }

        string? line = await readTask.ConfigureAwait(false);
        if (line is null)
        {
            throw new EndOfStreamException("The connection closed while idling.");
        }

        if (!string.Equals(line.Trim(), "DONE", StringComparison.OrdinalIgnoreCase))
        {
            await WriteLineAsync(command.Tag + " BAD Expected DONE", cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteLineAsync(command.Tag + " OK IDLE completed", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Re-reads the selected mailbox and announces the differences that the synchronisation worker introduced:
    /// removed messages are EXPUNGEd, changed flags are reported with an untagged FLAGS FETCH, and newly
    /// discovered messages raise EXISTS. Messages already known to the session keep their sequence numbers and
    /// UIDs, and a change that has already been announced is not reported again.
    /// </summary>
    private async Task RefreshSelectedMailboxAsync(CancellationToken cancellationToken)
    {
        ImapSelectedMailbox? selected = _selected;
        if (selected is null)
        {
            return;
        }

        IReadOnlyList<Message> stored;
        try
        {
            stored = await _store.ListMessagesAsync(selected.Folder.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }

        List<Message> current = [];
        foreach (Message message in stored)
        {
            if (!message.IsLocallyDeleted)
            {
                current.Add(message);
            }
        }

        Dictionary<Guid, Message> byId = new(current.Count);
        foreach (Message message in current)
        {
            byId[message.Id] = message;
        }

        // Announce removals from the highest sequence number down so that every remaining sequence number
        // stays valid for the subsequent untagged responses.
        List<int> removedIndices = [];
        for (int index = 0; index < selected.Messages.Count; index++)
        {
            if (!byId.ContainsKey(selected.Messages[index].Id))
            {
                removedIndices.Add(index);
            }
        }

        for (int i = removedIndices.Count - 1; i >= 0; i--)
        {
            int index = removedIndices[i];
            if (index >= selected.Messages.Count)
            {
                continue;
            }

            Message removed = selected.Messages[index];
            selected.Messages.RemoveAt(index);
            selected.Deleted.Remove(removed.Id);
            selected.Answered.Remove(removed.Id);
            selected.Draft.Remove(removed.Id);
            selected.Keywords.Remove(removed.Id);
            await WriteLineAsync(
                "* " + (index + 1).ToString(CultureInfo.InvariantCulture) + " EXPUNGE",
                cancellationToken).ConfigureAwait(false);
        }

        // Update existing messages in place, preserving sequence order and UIDs, and report changed flags only.
        HashSet<Guid> known = new(selected.Messages.Count);
        for (int index = 0; index < selected.Messages.Count; index++)
        {
            Message existing = selected.Messages[index];
            if (!byId.TryGetValue(existing.Id, out Message? refreshed))
            {
                continue;
            }

            known.Add(existing.Id);
            List<string> previousFlags = selected.GetFlags(existing);
            selected.Messages[index] = refreshed;
            List<string> updatedFlags = selected.GetFlags(refreshed);
            if (!previousFlags.SequenceEqual(updatedFlags, StringComparer.Ordinal))
            {
                await WriteLineAsync(
                    "* " + (index + 1).ToString(CultureInfo.InvariantCulture) + " FETCH (FLAGS "
                    + selected.FormatFlags(refreshed) + ")",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Append messages discovered by the synchronisation worker in store order so existing sequence
        // numbers and UIDs remain unchanged.
        List<Message> additions = [];
        foreach (Message message in current)
        {
            if (!known.Contains(message.Id))
            {
                additions.Add(message);
            }
        }

        if (additions.Count > 0)
        {
            selected.Messages.AddRange(additions);
            await WriteLineAsync(
                "* " + selected.Messages.Count.ToString(CultureInfo.InvariantCulture) + " EXISTS",
                cancellationToken).ConfigureAwait(false);
        }

        uint highestUid = selected.Messages.Count == 0 ? 0 : selected.Messages.Max(static message => message.LocalUid);
        if (highestUid >= selected.UidNext)
        {
            selected.UidNext = highestUid == uint.MaxValue ? highestUid : highestUid + 1;
        }
    }

    private async Task<List<Folder>> LoadFoldersAsync(CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            return [];
        }

        IReadOnlyList<Folder> stored = await _store.ListFoldersAsync(_account.Id, cancellationToken).ConfigureAwait(false);
        List<Folder> result = [];
        foreach (Folder folder in stored)
        {
            if (!folder.Flags.Contains(FolderDeletedFlag, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(folder);
            }
        }

        return result;
    }

    private async Task<Folder?> FindFolderAsync(string name, CancellationToken cancellationToken)
    {
        List<Folder> folders = await LoadFoldersAsync(cancellationToken).ConfigureAwait(false);
        return FindFolder(folders, name);
    }

    private static Folder? FindFolder(IReadOnlyList<Folder> folders, string name)
    {
        StringComparison comparison = string.Equals(name, "INBOX", StringComparison.OrdinalIgnoreCase)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (Folder folder in folders)
        {
            if (string.Equals(folder.FullName, name, comparison))
            {
                return folder;
            }
        }

        foreach (Folder folder in folders)
        {
            if (string.Equals(folder.Name, name, comparison))
            {
                return folder;
            }
        }

        return null;
    }

    private static string NormalizeMailboxName(string name)
    {
        if (string.Equals(name, "INBOX", StringComparison.OrdinalIgnoreCase))
        {
            return "INBOX";
        }

        if (name.StartsWith("INBOX/", StringComparison.OrdinalIgnoreCase))
        {
            return "INBOX" + name[5..];
        }

        return name;
    }

    private static string DecodeMailboxName(string value)
    {
        return ModifiedUtf7.Decode(value);
    }

    private static string DetectDelimiter(IReadOnlyList<Folder> folders)
    {
        bool hasSlash = false;
        bool hasDot = false;
        foreach (Folder folder in folders)
        {
            if (folder.FullName.Contains('/', StringComparison.Ordinal))
            {
                hasSlash = true;
            }
            else if (!string.Equals(folder.FullName, "INBOX", StringComparison.OrdinalIgnoreCase)
                && folder.FullName.Contains('.', StringComparison.Ordinal))
            {
                hasDot = true;
            }
        }

        return !hasSlash && hasDot ? "." : "/";
    }

    private async Task WriteListLineAsync(
        string responseName,
        Folder folder,
        IReadOnlyList<Folder> folders,
        string delimiter,
        CancellationToken cancellationToken)
    {
        List<string> flags = BuildFolderFlags(folder, folders, delimiter);
        string encodedName = ModifiedUtf7.Encode(folder.FullName);
        string line = "* " + responseName + " (" + string.Join(' ', flags) + ") "
            + ImapOutput.Quote(delimiter) + " " + ImapOutput.Quote(encodedName);
        await WriteLineAsync(line, cancellationToken).ConfigureAwait(false);
    }

    private static List<string> BuildFolderFlags(Folder folder, IReadOnlyList<Folder> folders, string delimiter)
    {
        List<string> flags = [];
        string type = folder.Type.ToUpperInvariant();
        string name = folder.Name.ToUpperInvariant();
        bool isInbox = string.Equals(folder.FullName, "INBOX", StringComparison.OrdinalIgnoreCase);
        if (!isInbox)
        {
            if (type.Contains("SENT", StringComparison.Ordinal) || name is "SENT" or "SENT ITEMS" or "SENT MESSAGES")
            {
                flags.Add("\\Sent");
            }
            else if (type.Contains("DRAFT", StringComparison.Ordinal) || name is "DRAFTS" or "DRAFT")
            {
                flags.Add("\\Drafts");
            }
            else if (type.Contains("TRASH", StringComparison.Ordinal) || type.Contains("DELETED", StringComparison.Ordinal)
                || name is "TRASH" or "DELETED" or "BIN")
            {
                flags.Add("\\Trash");
            }
            else if (type.Contains("JUNK", StringComparison.Ordinal) || type.Contains("SPAM", StringComparison.Ordinal)
                || name is "JUNK" or "SPAM")
            {
                flags.Add("\\Junk");
            }
            else if (type.Contains("ARCHIVE", StringComparison.Ordinal) || name == "ARCHIVE")
            {
                flags.Add("\\Archive");
            }
            else if (type.Contains("ALL", StringComparison.Ordinal) || name is "ALL" or "ALL MAIL")
            {
                flags.Add("\\All");
            }
        }

        foreach (string flag in folder.Flags)
        {
            if (string.Equals(flag, "\\Noselect", StringComparison.OrdinalIgnoreCase)
                || string.Equals(flag, "\\NoSelect", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(flag, "\\Sent", StringComparison.OrdinalIgnoreCase)
                || string.Equals(flag, "\\Drafts", StringComparison.OrdinalIgnoreCase)
                || string.Equals(flag, "\\Trash", StringComparison.OrdinalIgnoreCase)
                || string.Equals(flag, "\\Junk", StringComparison.OrdinalIgnoreCase)
                || string.Equals(flag, "\\Archive", StringComparison.OrdinalIgnoreCase)
                || string.Equals(flag, "\\All", StringComparison.OrdinalIgnoreCase)
                || string.Equals(flag, "\\Flagged", StringComparison.OrdinalIgnoreCase))
            {
                if (!flags.Contains(flag, StringComparer.OrdinalIgnoreCase))
                {
                    flags.Add(flag);
                }
            }
        }

        bool hasChildren = folders.Any(other =>
            !string.Equals(other.FullName, folder.FullName, StringComparison.Ordinal)
            && other.FullName.StartsWith(folder.FullName + delimiter, StringComparison.Ordinal));
        flags.Add(hasChildren ? "\\HasChildren" : "\\HasNoChildren");
        return flags;
    }

    private static string CombinePattern(string reference, string pattern, string delimiter)
    {
        if (reference.Length == 0)
        {
            return pattern;
        }

        if (pattern.Length == 0)
        {
            return reference + delimiter;
        }

        if (reference.EndsWith(delimiter, StringComparison.Ordinal) || pattern.StartsWith(delimiter, StringComparison.Ordinal))
        {
            return reference + pattern;
        }

        return reference + delimiter + pattern;
    }

    private static bool MatchesPattern(string pattern, string name, string delimiter)
    {
        int rows = pattern.Length + 1;
        int columns = name.Length + 1;
        bool[,] match = new bool[rows, columns];
        match[0, 0] = true;
        char delimiterCharacter = delimiter.Length > 0 ? delimiter[0] : '/';
        for (int i = 0; i < pattern.Length; i++)
        {
            char token = pattern[i];
            for (int j = 0; j <= name.Length; j++)
            {
                if (!match[i, j])
                {
                    continue;
                }

                if (token == '*')
                {
                    match[i + 1, j] = true;
                    if (j < name.Length)
                    {
                        match[i, j + 1] = true;
                    }
                }
                else if (token == '%')
                {
                    match[i + 1, j] = true;
                    if (j < name.Length && name[j] != delimiterCharacter)
                    {
                        match[i, j + 1] = true;
                    }
                }
                else if (j < name.Length && char.ToUpperInvariant(token) == char.ToUpperInvariant(name[j]))
                {
                    match[i + 1, j + 1] = true;
                }
            }
        }

        return match[pattern.Length, name.Length];
    }

    private static List<string> ParseParenthesizedList(
        IReadOnlyList<ImapArgument> arguments,
        int startIndex,
        bool allowBare)
    {
        List<string> items = [];
        if (startIndex >= arguments.Count)
        {
            return items;
        }

        int index = startIndex;
        if (arguments[index].IsListStart)
        {
            index++;
            while (index < arguments.Count && !arguments[index].IsListEnd)
            {
                if (!arguments[index].IsListStart && !arguments[index].IsListEnd)
                {
                    items.Add(arguments[index].Text);
                }

                index++;
            }

            return items;
        }

        if (!allowBare)
        {
            throw new ImapSyntaxException("A parenthesized list is required.");
        }

        while (index < arguments.Count)
        {
            if (arguments[index].IsListStart || arguments[index].IsListEnd)
            {
                break;
            }

            items.Add(arguments[index].Text);
            index++;
        }

        return items;
    }

    private static string AddressFromList(InternetAddressList? list)
    {
        List<string> values = AddressList(list);
        return values.Count == 0 ? string.Empty : values[0];
    }

    private static List<string> AddressList(InternetAddressList? list)
    {
        List<string> result = [];
        if (list is null)
        {
            return result;
        }

        foreach (InternetAddress address in list)
        {
            if (address is MailboxAddress mailbox)
            {
                if (!string.IsNullOrEmpty(mailbox.Name))
                {
                    result.Add(mailbox.Name + " <" + mailbox.Address + ">");
                }
                else if (!string.IsNullOrEmpty(mailbox.Address))
                {
                    result.Add(mailbox.Address);
                }
            }
            else
            {
                string text = address.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    private Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        return _connection.WriteLineAsync(line, cancellationToken);
    }

    private static string Sanitize(string message)
    {
        string singleLine = message.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        return singleLine.Length <= 200 ? singleLine : singleLine[..200];
    }
}
