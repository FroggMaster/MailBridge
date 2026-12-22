using System.Globalization;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;

namespace MailBridge.Application;

/// <summary>
/// The application services. Every business rule that is neither provider specific nor protocol specific
/// lives here, so that the dashboard, the command line and the workers all behave the same way.
/// </summary>
public sealed class ApplicationServices
{
    private readonly IMailStore _store;
    private readonly AccountStateTracker _states;

    /// <summary>Creates the services.</summary>
    public ApplicationServices(IMailStore store, AccountStateTracker states)
    {
        _store = store;
        _states = states;
    }

    /// <summary>The store the services read and write.</summary>
    public IMailStore Store => _store;

    /// <summary>The authentication state of the accounts.</summary>
    public AccountStateTracker States => _states;

    /// <summary>Adds an account.</summary>
    /// <param name="request">The account to add.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<OperationResult> AddAccountAsync(AddAccountRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Address))
        {
            return new OperationResult(false, "An address is required.");
        }

        string address = request.Address.Trim();
        Account? existing = await _store.FindAccountByAddressAsync(address, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return new OperationResult(false, "The account " + address + " already exists.");
        }

        Account account = new(
            Guid.NewGuid(),
            string.IsNullOrWhiteSpace(request.DisplayName) ? address : request.DisplayName.Trim(),
            address,
            string.IsNullOrWhiteSpace(request.ProviderId) ? "mailcom" : request.ProviderId.Trim(),
            true,
            false,
            DateTimeOffset.UtcNow,
            null,
            null,
            null,
            0);

        Account stored = await _store.AddAccountAsync(account, cancellationToken).ConfigureAwait(false);
        _states.Register(stored.Id, "not connected");
        MailBridgeLog.Info("Account", "Account added: " + stored.Address + " (" + stored.Id.ToString("N") + ")");
        return new OperationResult(true, "The account " + stored.Address + " was added.");
    }

    /// <summary>Sets the local protocol password of an account.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="password">The password.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<OperationResult> SetPasswordAsync(Guid accountId, string password, CancellationToken cancellationToken)
    {
        Account? account = await _store.GetAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new OperationResult(false, "The account was not found.");
        }

        if (string.IsNullOrEmpty(password))
        {
            return new OperationResult(false, "A password is required.");
        }

        (string hash, string salt, int iterations) = Core.Security.PasswordHasher.Hash(password);
        await _store.UpdateAccountAsync(account with
        {
            LocalPasswordHash = hash,
            LocalPasswordSalt = salt,
            LocalPasswordIterations = iterations,
        }, cancellationToken).ConfigureAwait(false);

        MailBridgeLog.Info("Account", "The local protocol password of " + account.Address + " was set.");
        return new OperationResult(true, "The local protocol password was set.");
    }

    /// <summary>Enables or disables an account.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="enabled">Whether the account should synchronise.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<OperationResult> SetEnabledAsync(Guid accountId, bool enabled, CancellationToken cancellationToken)
    {
        Account? account = await _store.GetAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new OperationResult(false, "The account was not found.");
        }

        await _store.UpdateAccountAsync(account with { Enabled = enabled }, cancellationToken).ConfigureAwait(false);
        MailBridgeLog.Info("Account", "The account " + account.Address + " was " + (enabled ? "enabled" : "disabled") + ".");
        return new OperationResult(true, "The account was " + (enabled ? "enabled" : "disabled") + ".");
    }

    /// <summary>Removes an account. The stored mail is kept.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<OperationResult> RemoveAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        Account? account = await _store.GetAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new OperationResult(false, "The account was not found.");
        }

        await _store.RemoveAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        MailBridgeLog.Info("Account", "The account " + account.Address + " was removed. The stored mail was kept.");
        return new OperationResult(true, "The account was removed. The stored mail was kept.");
    }

    /// <summary>Reports the state of the service.</summary>
    /// <param name="startedUtc">When the service started.</param>
    /// <param name="listeners">The protocol listeners.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The status.</returns>
    public async Task<ServiceStatus> GetStatusAsync(
        DateTimeOffset startedUtc,
        IReadOnlyList<ListenerStatus> listeners,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<Account> accounts = await _store.ListAccountsAsync(cancellationToken).ConfigureAwait(false);
        List<AccountStatus> statuses = [];
        long storedMessages = 0;

        foreach (Account account in accounts)
        {
            IReadOnlyList<Folder> folders = await _store.ListFoldersAsync(account.Id, cancellationToken).ConfigureAwait(false);
            int accountMessages = 0;
            foreach (Folder folder in folders)
            {
                accountMessages += await _store.CountMessagesAsync(folder.Id, cancellationToken).ConfigureAwait(false);
            }

            storedMessages += accountMessages;
            statuses.Add(new AccountStatus(
                account.Id,
                account.DisplayName,
                account.Address,
                account.ProviderId,
                account.Enabled,
                account.Paused,
                _states.StateOf(account.Id),
                accountMessages,
                folders.Count,
                _states.LastSyncOf(account.Id),
                account.LastHumanLoginUtc,
                _states.LastErrorOf(account.Id)));
        }

        int activeQueued = await _store.CountOutgoingAsync(
            [
                OutgoingState.Pending,
                OutgoingState.Processing,
                OutgoingState.RetryScheduled,
                OutgoingState.AuthenticationRequired,
                OutgoingState.Uncertain,
            ],
            cancellationToken).ConfigureAwait(false);

        return new ServiceStatus(
            ProductVersion,
            startedUtc,
            (long)(DateTimeOffset.UtcNow - startedUtc).TotalSeconds,
            statuses,
            activeQueued,
            storedMessages,
            0,
            listeners);
    }

    /// <summary>The version of the service.</summary>
    public static string ProductVersion =>
        typeof(ApplicationServices).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}

/// <summary>
/// Keeps the runtime state of the accounts, which is not stored: the authentication state, when the
/// account last synchronised and the last error.
/// </summary>
public sealed class AccountStateTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, string> _authentication = [];
    private readonly Dictionary<Guid, DateTimeOffset?> _lastSync = [];
    private readonly Dictionary<Guid, string?> _lastError = [];
    private readonly Dictionary<Guid, IReadOnlyList<string>> _pendingFolders = [];
    private readonly Dictionary<Guid, string> _currentSyncFolder = [];

    /// <summary>Records the authentication state of an account.</summary>
    public void Register(Guid accountId, string state)
    {
        lock (_gate)
        {
            _authentication[accountId] = state;
        }
    }

    /// <summary>Records the authentication state of an account.</summary>
    public void SetAuthentication(Guid accountId, string state)
    {
        lock (_gate)
        {
            _authentication[accountId] = state;
        }
    }

    /// <summary>The authentication state of an account.</summary>
    public string StateOf(Guid accountId)
    {
        lock (_gate)
        {
            return _authentication.TryGetValue(accountId, out string? state) ? state : "unknown";
        }
    }

    /// <summary>Records that an account synchronised.</summary>
    public void SetLastSync(Guid accountId, DateTimeOffset when)
    {
        lock (_gate)
        {
            _lastSync[accountId] = when;
        }
    }

    /// <summary>When the account last synchronised.</summary>
    public DateTimeOffset? LastSyncOf(Guid accountId)
    {
        lock (_gate)
        {
            return _lastSync.TryGetValue(accountId, out DateTimeOffset? value) ? value : null;
        }
    }

    /// <summary>Records the last error of an account.</summary>
    public void SetError(Guid accountId, string? error)
    {
        lock (_gate)
        {
            _lastError[accountId] = error;
        }
    }

    /// <summary>The last error of an account.</summary>
    public string? LastErrorOf(Guid accountId)
    {
        lock (_gate)
        {
            return _lastError.TryGetValue(accountId, out string? error) ? error : null;
        }
    }

    /// <summary>Records the folders whose mail is still being fetched.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="folders">The folders that were not finished, or an empty list when none are.</param>
    public void SetPendingFolders(Guid accountId, IReadOnlyList<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        IReadOnlyList<string> snapshot = [.. folders];
        lock (_gate)
        {
            _pendingFolders[accountId] = snapshot;
        }
    }

    /// <summary>The folders whose mail is still being fetched.</summary>
    public IReadOnlyList<string> PendingFoldersOf(Guid accountId)
    {
        lock (_gate)
        {
            return _pendingFolders.TryGetValue(accountId, out IReadOnlyList<string>? folders) ? folders : [];
        }
    }

    /// <summary>Records the folder an account's pass is processing, or clears it.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="folder">The folder name, or null when no folder is being processed.</param>
    public void SetCurrentSyncFolder(Guid accountId, string? folder)
    {
        lock (_gate)
        {
            if (folder is null)
            {
                _currentSyncFolder.Remove(accountId);
                return;
            }

            _currentSyncFolder[accountId] = folder;
        }
    }

    /// <summary>The folder an account's pass is processing, when there is one.</summary>
    /// <param name="accountId">The account.</param>
    /// <returns>The folder name, or null when no folder is being processed.</returns>
    public string? CurrentSyncFolderOf(Guid accountId)
    {
        lock (_gate)
        {
            return _currentSyncFolder.TryGetValue(accountId, out string? folder) ? folder : null;
        }
    }
}
