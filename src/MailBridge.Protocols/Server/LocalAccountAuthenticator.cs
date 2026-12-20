using System.Net;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Core.Security;

namespace MailBridge.Protocols.Server;

/// <summary>
/// Applies the per-connection authentication throttling around a local credential check. The credential check
/// is either the host supplied delegate or the stored account password hash, and the attempted secret is never
/// logged.
/// </summary>
internal sealed class LocalAccountAuthenticator
{
    /// <summary>The number of failed attempts after which the connection is closed.</summary>
    public const int MaximumFailures = 5;

    private readonly Func<string, string, bool>? _verifier;
    private readonly IMailStore? _store;
    private readonly string _protocolName;
    private readonly string? _remoteAddress;
    private int _failedAttempts;

    /// <summary>Initializes a new instance using the host supplied credential check.</summary>
    /// <param name="verifier">The delegate that checks a username and password.</param>
    /// <param name="protocolName">The protocol name written to the audit log.</param>
    /// <param name="remoteEndPoint">The remote endpoint, used only for the audit log.</param>
    public LocalAccountAuthenticator(Func<string, string, bool> verifier, string protocolName, EndPoint? remoteEndPoint = null)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(protocolName);
        _verifier = verifier;
        _protocolName = protocolName;
        _remoteAddress = remoteEndPoint?.ToString();
    }

    /// <summary>Initializes a new instance that verifies against the account's stored local password hash.</summary>
    /// <param name="store">The store that holds the account records.</param>
    /// <param name="protocolName">The protocol name written to the audit log.</param>
    /// <param name="remoteEndPoint">The remote endpoint, used only for the audit log.</param>
    public LocalAccountAuthenticator(IMailStore store, string protocolName, EndPoint? remoteEndPoint = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(protocolName);
        _store = store;
        _protocolName = protocolName;
        _remoteAddress = remoteEndPoint?.ToString();
    }

    /// <summary>The number of failed authentication attempts on this connection.</summary>
    public int FailedAttempts => Volatile.Read(ref _failedAttempts);

    /// <summary>Whether the connection has exhausted its failed authentication attempts.</summary>
    public bool IsLockedOut => FailedAttempts >= MaximumFailures;

    /// <summary>Verifies a username and password, applying the failure counter, audit log and delay.</summary>
    /// <param name="username">The account address or username.</param>
    /// <param name="password">The local protocol password. It is never logged.</param>
    /// <param name="cancellationToken">Cancels the lookup and any delay.</param>
    /// <returns>Whether the credentials were accepted.</returns>
    public async Task<bool> VerifyAsync(string username, string password, CancellationToken cancellationToken)
    {
        if (IsLockedOut)
        {
            throw new AuthenticationLockedOutException();
        }

        string trimmedUser = username.Trim();
        bool verified = false;
        if (trimmedUser.Length > 0)
        {
            if (_verifier is not null)
            {
                verified = _verifier(trimmedUser, password);
            }
            else if (_store is not null)
            {
                Account? account = await _store.FindAccountByAddressAsync(trimmedUser, cancellationToken).ConfigureAwait(false);
                if (account is not null
                    && account.Enabled
                    && !string.IsNullOrEmpty(account.LocalPasswordHash)
                    && !string.IsNullOrEmpty(account.LocalPasswordSalt)
                    && account.LocalPasswordIterations > 0)
                {
                    verified = PasswordHasher.Verify(
                        password,
                        account.LocalPasswordHash!,
                        account.LocalPasswordSalt!,
                        account.LocalPasswordIterations);
                }
            }
        }

        if (verified)
        {
            Volatile.Write(ref _failedAttempts, 0);
            return true;
        }

        int failures = Interlocked.Increment(ref _failedAttempts);
        Dictionary<string, object?> properties = new(StringComparer.Ordinal)
        {
            ["protocol"] = _protocolName,
            ["remote"] = _remoteAddress ?? "unknown",
            ["account"] = trimmedUser,
            ["attempts"] = failures,
        };
        MailBridgeLog.Warn("Auth", "Local protocol authentication failed.", properties);

        if (failures >= MaximumFailures)
        {
            throw new AuthenticationLockedOutException();
        }

        if (failures >= 2)
        {
            int delayMilliseconds = Math.Min(2000, 200 * (1 << Math.Min(4, failures - 2)));
            await Task.Delay(delayMilliseconds, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Verifies a username and password and resolves the matching account.</summary>
    /// <param name="username">The account address.</param>
    /// <param name="password">The local protocol password. It is never logged.</param>
    /// <param name="cancellationToken">Cancels the lookup and any delay.</param>
    /// <returns>The matching account, or null when the credentials are not valid.</returns>
    public async Task<Account?> AuthenticateAsync(string username, string password, CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            throw new InvalidOperationException("This authenticator uses a host supplied verifier and has no store.");
        }

        if (!await VerifyAsync(username, password, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return await _store.FindAccountByAddressAsync(username.Trim(), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Raised when a connection has used all of its permitted local authentication attempts.</summary>
internal sealed class AuthenticationLockedOutException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="AuthenticationLockedOutException"/> class.</summary>
    public AuthenticationLockedOutException()
        : base("Too many failed authentication attempts on this connection.")
    {
    }
}
