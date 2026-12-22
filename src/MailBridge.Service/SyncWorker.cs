using System.Collections.Concurrent;
using System.Globalization;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Storage;
using MailBridge.Sync;

namespace MailBridge.Service;

/// <summary>
/// Runs the synchronisation scheduler. Full passes cover every enabled account, one account at a time,
/// and a failure in one account never stops another. A pass that the provider's request budget cuts short
/// is retried after the interval with the same window, so no message is skipped. Quick polls of the Inbox
/// and Sent folder run on their own loop, so a long full pass does not postpone new mail.
/// </summary>
public sealed class SyncWorker : BackgroundService
{
    private const int MessagesPerFolderPerPass = 200;
    private const int PendingStateBatchSize = 100;
    private const int PausedRetrySeconds = 20;

    private readonly RuntimeState _runtime;
    private readonly AccountStateTracker _tracker;
    private readonly SynchronizationOptions _options;
    private readonly SyncWindows _windows;
    private readonly RepeatedFailureReporter _failures = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _accountGates = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _quickPollGates = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _pendingStateGates = new();
    private readonly object _folderTrackingGate = new();
    private readonly Dictionary<Guid, object> _folderProgressOwners = [];
    private volatile bool _fullPassPaused;

    /// <summary>Creates the worker.</summary>
    public SyncWorker(RuntimeState runtime, AccountStateTracker tracker, SynchronizationOptions options, SyncWindows windows)
    {
        _runtime = runtime;
        _tracker = tracker;
        _options = options;
        _windows = windows;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        MailBridgeLog.Info(
            "Sync",
            "The synchronisation worker started. Interval: " + _options.IntervalSeconds.ToString(CultureInfo.InvariantCulture) + " seconds, initial window: "
            + _options.InitialWindowDays.ToString(CultureInfo.InvariantCulture) + " days.");

        await Task.Yield();

        Task fullPasses = RunFullPassLoopAsync(stoppingToken);
        Task quickPolls = RunQuickPollLoopAsync(stoppingToken);
        await Task.WhenAll(fullPasses, quickPolls).ConfigureAwait(false);

        MailBridgeLog.Info("Sync", "The synchronisation worker stopped.");
    }

    /// <summary>
    /// Runs full passes back to back with the configured interval or the retry delay of a paused pass.
    /// A single loop owns the full pass so two full passes never run at the same time.
    /// </summary>
    /// <param name="stoppingToken">Cancellation.</param>
    private async Task RunFullPassLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            (bool paused, TimeSpan? retryAfter) = (false, null);
            _fullPassPaused = false;
            try
            {
                (paused, retryAfter) = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                MailBridgeLog.Error("Sync", "The synchronisation pass failed: " + ex.Message);
            }

            _fullPassPaused = paused;

            try
            {
                // A pass that paused because the request budget ran out resumes as soon as the budget says
                // the window has room again; a pass that completed waits the full interval.
                TimeSpan delay = paused
                    ? (retryAfter is { } waitSeconds
                        ? BudgetRetryDelay(waitSeconds)
                        : TimeSpan.FromSeconds(PausedRetrySeconds))
                    : TimeSpan.FromSeconds(Math.Max(5, _options.IntervalSeconds));
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Polls the Inbox and Sent folder on its own interval, independently of the full pass loop. Pausing
    /// a quick poll backs the quick poll off without postponing or duplicating a full pass.
    /// </summary>
    /// <param name="stoppingToken">Cancellation.</param>
    private async Task RunQuickPollLoopAsync(CancellationToken stoppingToken)
    {
        if (_options.QuickPollSeconds <= 0)
        {
            return;
        }

        TimeSpan pollInterval = TimeSpan.FromSeconds(Math.Max(5, _options.QuickPollSeconds));
        TimeSpan delay = pollInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                delay = pollInterval;

                // A full pass paused at its request budget leaves no room for the short poll until the
                // full pass starts again; during a running full pass the quick poll is allowed through.
                if (_fullPassPaused)
                {
                    continue;
                }

                (bool quickPaused, TimeSpan? quickRetryAfter) = await RunQuickPollOnceAsync(stoppingToken).ConfigureAwait(false);
                if (quickPaused)
                {
                    delay = BudgetRetryDelay(quickRetryAfter ?? TimeSpan.FromSeconds(PausedRetrySeconds));
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                MailBridgeLog.Error("Sync", "The quick poll failed: " + ex.Message);
            }
        }
    }

    /// <summary>Returns how long to wait when the request budget says a retry is allowed at a time.</summary>
    /// <param name="retryAfter">How long until the budget allows another request.</param>
    /// <returns>The retry delay, clamped to a bounded range.</returns>
    private static TimeSpan BudgetRetryDelay(TimeSpan retryAfter)
    {
        return TimeSpan.FromSeconds(Math.Clamp(retryAfter.TotalSeconds + 1.0, 2.0, 300.0));
    }

    /// <summary>Polls the inbox and the Sent folder of every enabled account between full passes.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>Whether an account paused at its request budget, and the longest retry delay.</returns>
    public async Task<(bool Paused, TimeSpan? RetryAfter)> RunQuickPollOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Account> accounts = await _runtime.Store.ListAccountsAsync(cancellationToken).ConfigureAwait(false);
        bool paused = false;
        TimeSpan? retryAfter = null;
        foreach (Account account in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!account.Enabled || account.Paused)
            {
                continue;
            }

            IProviderTransport? transport = _runtime.GetTransport(account);
            if (transport is null)
            {
                continue;
            }

            SyncResult result = await RunAccountAsync(account, transport, cancellationToken, quickPoll: true).ConfigureAwait(false);
            bool budgetPaused = result.Paused && result.RetryAfter is not null;
            paused |= budgetPaused;
            if (budgetPaused && result.RetryAfter is { } wait && (retryAfter is null || wait > retryAfter.Value))
            {
                retryAfter = wait;
            }
        }

        return (paused, retryAfter);
    }

    /// <summary>Runs one pass over every enabled account.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>Whether at least one account paused at its request budget, and how long until it should resume.</returns>
    public async Task<(bool Paused, TimeSpan? RetryAfter)> RunOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Account> accounts = await _runtime.Store.ListAccountsAsync(cancellationToken).ConfigureAwait(false);
        bool paused = false;
        TimeSpan? retryAfter = null;

        _failures.ForgetMissing(accounts.Select(static account => account.Id).ToList());

        foreach (Account account in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!account.Enabled || account.Paused)
            {
                continue;
            }

            IProviderTransport? transport = _runtime.GetTransport(account);
            if (transport is null)
            {
                _tracker.SetError(account.Id, "no transport is registered for provider " + account.ProviderId);
                continue;
            }

            SyncResult result = await RunAccountAsync(account, transport, cancellationToken).ConfigureAwait(false);
            bool budgetPaused = result.Paused && result.RetryAfter is not null;
            paused |= budgetPaused;
            if (budgetPaused && result.RetryAfter is { } wait && (retryAfter is null || wait > retryAfter.Value))
            {
                retryAfter = wait;
            }
        }

        return (paused, retryAfter);
    }

    /// <summary>Reports whether a synchronisation pass is currently running for an account.</summary>
    /// <param name="accountId">The account.</param>
    /// <returns>True when a scheduled, quick or manual pass holds the account's full or quick gate.</returns>
    public bool IsAccountPassRunning(Guid accountId)
    {
        return IsGateHeld(_accountGates, accountId) || IsGateHeld(_quickPollGates, accountId);
    }

    /// <summary>Reports whether a pass currently holds a per-account gate.</summary>
    /// <param name="gates">The gate dictionary to inspect.</param>
    /// <param name="accountId">The account.</param>
    /// <returns>True when the gate exists and has been taken.</returns>
    private static bool IsGateHeld(ConcurrentDictionary<Guid, SemaphoreSlim> gates, Guid accountId)
    {
        return gates.TryGetValue(accountId, out SemaphoreSlim? gate) && gate.CurrentCount == 0;
    }

    /// <summary>Runs one pass for one account.</summary>
    /// <param name="account">The account.</param>
    /// <param name="transport">The account's transport.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="quickPoll">
    /// Whether the pass covers only the inbox and the Sent folder, as the short poll between full passes does.
    /// </param>
    /// <returns>The pass result.</returns>
    public async Task<SyncResult> RunAccountAsync(
        Account account,
        IProviderTransport transport,
        CancellationToken cancellationToken,
        bool quickPoll = false)
    {
        // Full and manual passes serialize on the account gate. Quick polls use their own gate so a
        // long full-folder sweep does not hold up the inbox and Sent poll, while successive quick
        // polls still serialize with each other.
        ConcurrentDictionary<Guid, SemaphoreSlim> gates = quickPoll ? _quickPollGates : _accountGates;
        SemaphoreSlim gate = gates.GetOrAdd(account.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunAccountCoreAsync(account, transport, cancellationToken, quickPoll).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SyncResult> RunAccountCoreAsync(
        Account account,
        IProviderTransport transport,
        CancellationToken cancellationToken,
        bool quickPoll)
    {
        DateTimeOffset passStartedUtc = DateTimeOffset.UtcNow;
        DateTimeOffset since = _windows.SinceFor(account.Id, _options);
        object? folderProgressOwner = BeginFolderProgress(account.Id, quickPoll);

        try
        {
            PendingStateResult pendingStateResult = await PushPendingStatesAsync(account.Id, transport, cancellationToken).ConfigureAwait(false);
            if (!pendingStateResult.Completed || pendingStateResult.Paused)
            {
                SyncResult pendingResult = new(
                    0,
                    0,
                    0,
                    0,
                    pendingStateResult.Completed,
                    pendingStateResult.StopReason,
                    pendingStateResult.Paused,
                    pendingStateResult.RetryAfter,
                    pendingStateResult.FailureKey);
                ApplyResultOutcome(account, pendingResult, quickPoll, passStartedUtc);
                return pendingResult;
            }

            IReadOnlyList<string>? quickFolders = null;
            if (quickPoll)
            {
                IReadOnlyList<Folder> folders = await _runtime.Store.ListFoldersAsync(account.Id, cancellationToken).ConfigureAwait(false);
                List<string> wanted = [];
                foreach (Folder folder in folders)
                {
                    if (string.Equals(folder.Type, "INBOX", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(folder.Type, "SENT", StringComparison.OrdinalIgnoreCase))
                    {
                        wanted.Add(folder.ProviderFolderId);
                    }
                }

                if (wanted.Count == 0)
                {
                    return new SyncResult(0, 0, 0, 0, true, null);
                }

                quickFolders = wanted;
            }

            SyncEngine engine = new(_runtime.Store, _runtime.Blobs, transport);
            SyncScope scope = new(
                Since: since,
                IncludeAllFolders: quickFolders is null,
                FolderProviderIds: quickFolders,
                MaxMessagesPerFolder: MessagesPerFolderPerPass,
                FetchBodies: true,
                FetchAttachments: true,
                Quiet: quickFolders is not null,
                RefreshExisting: quickFolders is null);
            SyncResult result = await engine.RunAsync(
                account.Id,
                scope,
                cancellationToken,
                folder => SetCurrentSyncFolder(account.Id, folderProgressOwner, folder)).ConfigureAwait(false);

            ApplyResultOutcome(account, result, quickPoll, passStartedUtc);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _tracker.SetError(account.Id, ex.Message);
            MailBridgeLog.Error("Sync", "The synchronisation of " + account.Address + " failed: " + ex.Message);
            return new SyncResult(0, 0, 0, 0, false, ex.Message);
        }
        finally
        {
            EndFolderProgress(account.Id, folderProgressOwner);
        }
    }

    /// <summary>
    /// Claims the live folder progress for a pass. A full pass owns it over a concurrent quick
    /// poll, so the short poll cannot overwrite or clear the folder the sweep is processing.
    /// </summary>
    /// <param name="accountId">The account.</param>
    /// <param name="quickPoll">Whether this is a quick poll.</param>
    /// <returns>The ownership token for this pass, or null when another pass already owns it.</returns>
    private object? BeginFolderProgress(Guid accountId, bool quickPoll)
    {
        lock (_folderTrackingGate)
        {
            if (quickPoll && _folderProgressOwners.ContainsKey(accountId))
            {
                return null;
            }

            object owner = new();
            _folderProgressOwners[accountId] = owner;
            return owner;
        }
    }

    /// <summary>Updates the live folder progress when the pass still owns it.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="owner">The pass ownership token.</param>
    /// <param name="folder">The folder being processed, or null when it finished.</param>
    private void SetCurrentSyncFolder(Guid accountId, object? owner, string? folder)
    {
        if (owner is null)
        {
            return;
        }

        lock (_folderTrackingGate)
        {
            if (!_folderProgressOwners.TryGetValue(accountId, out object? current)
                || !ReferenceEquals(current, owner))
            {
                return;
            }

            _tracker.SetCurrentSyncFolder(accountId, folder);
        }
    }

    /// <summary>Releases the live folder progress when the pass still owns it.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="owner">The pass ownership token.</param>
    private void EndFolderProgress(Guid accountId, object? owner)
    {
        if (owner is null)
        {
            return;
        }

        lock (_folderTrackingGate)
        {
            if (!_folderProgressOwners.TryGetValue(accountId, out object? current)
                || !ReferenceEquals(current, owner))
            {
                return;
            }

            _folderProgressOwners.Remove(accountId);
            _tracker.SetCurrentSyncFolder(accountId, null);
        }
    }

    /// <summary>Applies a pass result to the account tracker and reports its outcome.</summary>
    /// <param name="account">The account whose pass finished.</param>
    /// <param name="result">The pass result.</param>
    /// <param name="quickPoll">Whether the pass covered only the inbox and the Sent folder.</param>
    /// <param name="passStartedUtc">When the pass started.</param>
    private void ApplyResultOutcome(Account account, SyncResult result, bool quickPoll, DateTimeOffset passStartedUtc)
    {
        bool budgetPaused = result.Paused && result.RetryAfter is not null;
        if (result.Completed && !budgetPaused)
        {
            _tracker.SetAuthentication(account.Id, "connected");
            _tracker.SetError(account.Id, null);

            // The last sync time is when the account last ran a pass to its end without an error, whether
            // the pass finished the folder scan or paused at its message allowance; a pass cut short by a
            // failure leaves it alone.
            _tracker.SetLastSync(account.Id, DateTimeOffset.UtcNow);
            if (!quickPoll)
            {
                // A short poll must not speak for the other folders or move the shared window.
                // A paced backfill keeps the folders it did not finish so the dashboard can show them;
                // only a pass that finished its folders clears the list.
                _tracker.SetPendingFolders(account.Id, result.Paused ? result.PendingFolders ?? [] : []);
                if (!result.Paused)
                {
                    _windows.Advance(account.Id, passStartedUtc);
                }
            }

            ReportRecovery(account);
        }
        else if (result.Completed && budgetPaused)
        {
            // A budget pause is not a successful pass. Keep the current error/state visible and
            // let the scheduler honor RetryAfter instead of reporting a false recovery.
            if (!quickPoll)
            {
                _tracker.SetPendingFolders(account.Id, result.PendingFolders ?? []);
            }
        }
        else
        {
            bool needsOperator = string.Equals(
                result.FailureKey,
                SyncFailureKeys.NeedsOperator,
                StringComparison.Ordinal);
            if (needsOperator)
            {
                // The provider or the browser asked for a person; the account waits for an operator
                // initiated sign-in (mailbridge-cli login) and no automatic re-login is attempted.
                _tracker.SetAuthentication(account.Id, "needs operator");
            }

            _tracker.SetError(account.Id, result.StopReason);
            if (!quickPoll)
            {
                _tracker.SetPendingFolders(account.Id, result.PendingFolders ?? []);
            }

            ReportFailure(account, result.StopReason, result.FailureKey);
        }
    }

    /// <summary>
    /// Attempts to push every pending local read or flag change for an account to the provider.
    /// </summary>
    /// <param name="accountId">The account.</param>
    /// <param name="transport">The account's transport.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>
    /// The outcome of the push. A failed or deferred change never stops the remaining pending changes
    /// from being attempted, and pending values stay in the store until a later provider listing
    /// echoes the requested state.
    /// </returns>
    private async Task<PendingStateResult> PushPendingStatesAsync(
        Guid accountId,
        IProviderTransport transport,
        CancellationToken cancellationToken)
    {
        // A full pass and a quick poll may overlap on one account. Serializing just the pending push
        // keeps them from listing and pushing the same local change together while still letting the
        // quick poll run during the rest of a long folder sweep.
        SemaphoreSlim gate = _pendingStateGates.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PushPendingStatesCoreAsync(accountId, transport, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Pushes pending local message-state changes while the caller holds the pending gate.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="transport">The account's transport.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome of the push.</returns>
    private async Task<PendingStateResult> PushPendingStatesCoreAsync(
        Guid accountId,
        IProviderTransport transport,
        CancellationToken cancellationToken)
    {
        // The provider call is only an attempt. Pending values are deliberately retained until a
        // later provider listing echoes the requested state; a successfully accepted change is
        // recorded so it is not pushed again on every pass while the echo is awaited, and so a
        // later provider listing with a different value is recognised as newer provider state.
        IPendingStateTrackingStore? trackingStore = _runtime.Store as IPendingStateTrackingStore;
        IReadOnlyList<PendingMessageState> pendingMessages;
        if (trackingStore is not null)
        {
            pendingMessages = await trackingStore
                .ListPendingMessageStatePushesAsync(accountId, PendingStateBatchSize, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            IReadOnlyList<Message> legacyPending = await _runtime.Store
                .ListPendingMessageStatesAsync(accountId, PendingStateBatchSize, cancellationToken)
                .ConfigureAwait(false);
            pendingMessages = legacyPending
                .Select(static message => new PendingMessageState(message, false, false))
                .ToList();
        }

        int attempted = 0;
        int applied = 0;
        int failed = 0;
        int deferred = 0;
        bool authenticationRequired = false;
        string? authenticationReason = null;
        string? failureReason = null;
        TimeSpan? retryAfter = null;

        void Record(PendingMutationResult outcome)
        {
            if (outcome.Status == PendingMutationStatus.Applied)
            {
                applied++;
                return;
            }

            if (outcome.Status == PendingMutationStatus.Throttled)
            {
                deferred++;
                TimeSpan wait = outcome.RetryAfter ?? TimeSpan.FromSeconds(PausedRetrySeconds);
                if (retryAfter is null || wait > retryAfter.Value)
                {
                    retryAfter = wait;
                }

                return;
            }

            failed++;
            if (outcome.Status == PendingMutationStatus.AuthenticationRequired)
            {
                authenticationRequired = true;
                authenticationReason ??= outcome.Reason;
            }
            else
            {
                failureReason ??= outcome.Reason;
            }
        }

        foreach (PendingMessageState pendingEntry in pendingMessages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Message message = pendingEntry.Message;

            if (message.PendingRead is { } pendingRead && !pendingEntry.ReadPushed)
            {
                attempted++;
                PendingMutationResult outcome = await PushPendingStateMutationAsync(
                    accountId,
                    message,
                    "read",
                    pendingRead,
                    token => transport.SetReadStateAsync(accountId, message.ProviderMessageId, pendingRead, token),
                    cancellationToken).ConfigureAwait(false);
                Record(outcome);
                if (outcome.Status == PendingMutationStatus.Applied && trackingStore is not null)
                {
                    await trackingStore.MarkPendingStatePushedAsync(
                        message.Id,
                        pendingRead,
                        null,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            if (message.PendingFlagged is { } pendingFlagged && !pendingEntry.FlaggedPushed)
            {
                attempted++;
                PendingMutationResult outcome = await PushPendingStateMutationAsync(
                    accountId,
                    message,
                    "flagged",
                    pendingFlagged,
                    token => transport.SetFlaggedStateAsync(accountId, message.ProviderMessageId, pendingFlagged, token),
                    cancellationToken).ConfigureAwait(false);
                Record(outcome);
                if (outcome.Status == PendingMutationStatus.Applied && trackingStore is not null)
                {
                    await trackingStore.MarkPendingStatePushedAsync(
                        message.Id,
                        null,
                        pendingFlagged,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (attempted > 0)
        {
            Dictionary<string, object?> properties = new()
            {
                ["accountId"] = accountId.ToString("N"),
                ["attempted"] = attempted,
                ["applied"] = applied,
                ["failed"] = failed,
                ["deferred"] = deferred,
            };
            string summary = "The pending message-state push for account " + accountId.ToString("N") + " attempted "
                + attempted.ToString(CultureInfo.InvariantCulture) + " change(s): "
                + applied.ToString(CultureInfo.InvariantCulture) + " applied, "
                + failed.ToString(CultureInfo.InvariantCulture) + " failed, "
                + deferred.ToString(CultureInfo.InvariantCulture) + " deferred.";
            if (failed > 0 || deferred > 0)
            {
                MailBridgeLog.Warn("Sync", summary, properties);
            }
            else
            {
                MailBridgeLog.Debug("Sync", summary, properties);
            }
        }

        if (authenticationRequired)
        {
            return new PendingStateResult(
                false,
                false,
                null,
                "The provider requires operator action while pushing a local message-state change: " + authenticationReason,
                SyncFailureKeys.NeedsOperator);
        }

        if (failureReason is not null)
        {
            string reason = failed == 1
                ? "Could not push a local message-state change: " + failureReason
                : "Could not push " + failed.ToString(CultureInfo.InvariantCulture) + " local message-state changes: " + failureReason;
            return new PendingStateResult(false, false, null, reason, null);
        }

        if (deferred > 0)
        {
            // A budget pause is not a failure. Report it as paused with a concrete wait so the
            // scheduler honours it and the tracker does not report a false recovery.
            return new PendingStateResult(
                true,
                true,
                retryAfter ?? TimeSpan.FromSeconds(PausedRetrySeconds),
                null,
                null);
        }

        return new PendingStateResult(true, false, null, null, null);
    }

    /// <summary>Attempts one pending local state change against the provider.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="message">The local message with the pending change.</param>
    /// <param name="change">The name of the change, <c>read</c> or <c>flagged</c>.</param>
    /// <param name="value">The requested value.</param>
    /// <param name="push">The provider call.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The mutation outcome; provider failures are classified rather than thrown.</returns>
    private static async Task<PendingMutationResult> PushPendingStateMutationAsync(
        Guid accountId,
        Message message,
        string change,
        bool value,
        Func<CancellationToken, Task> push,
        CancellationToken cancellationToken)
    {
        Dictionary<string, object?> properties = new()
        {
            ["accountId"] = accountId.ToString("N"),
            ["messageId"] = message.Id.ToString("N"),
            ["providerMessageId"] = message.ProviderMessageId,
            ["change"] = change,
            ["value"] = value,
        };

        MailBridgeLog.Debug(
            "Sync",
            "Pushing a local " + change + " change for message " + message.ProviderMessageId + " to the provider.",
            properties);
        try
        {
            await push(cancellationToken).ConfigureAwait(false);
            MailBridgeLog.Debug(
                "Sync",
                "The provider accepted the local " + change + " change for message " + message.ProviderMessageId + ".",
                properties);
            return new PendingMutationResult(PendingMutationStatus.Applied, null, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ProviderAuthenticationRequiredException ex)
        {
            MailBridgeLog.Warn(
                "Sync",
                "The provider requires operator action before the local " + change + " change for message "
                + message.ProviderMessageId + " can be pushed: " + ex.Message,
                properties);
            return new PendingMutationResult(PendingMutationStatus.AuthenticationRequired, ex.Message, null);
        }
        catch (ProviderThrottledException ex)
        {
            MailBridgeLog.Info(
                "Sync",
                "The provider request budget deferred the local " + change + " change for message "
                + message.ProviderMessageId + ": " + ex.Message,
                properties);
            return new PendingMutationResult(PendingMutationStatus.Throttled, ex.Message, ex.RetryAfter);
        }
        catch (Exception ex)
        {
            MailBridgeLog.Warn(
                "Sync",
                "The local " + change + " change for message " + message.ProviderMessageId + " could not be pushed: "
                + ex.Message,
                properties);
            return new PendingMutationResult(PendingMutationStatus.Failed, ex.Message, null);
        }
    }

    private enum PendingMutationStatus
    {
        Applied,
        AuthenticationRequired,
        Throttled,
        Failed,
    }

    private readonly record struct PendingMutationResult(
        PendingMutationStatus Status,
        string? Reason,
        TimeSpan? RetryAfter);

    private readonly record struct PendingStateResult(
        bool Completed,
        bool Paused,
        TimeSpan? RetryAfter,
        string? StopReason,
        string? FailureKey);

    /// <summary>
    /// Reports a failed pass. The first failure is logged as an error and a failure that repeats
    /// unchanged is only mentioned again after a pause, so a condition that waits for the operator
    /// does not fill the log with the same line every pass.
    /// </summary>
    /// <param name="account">The account whose pass failed.</param>
    /// <param name="reason">Why the pass failed.</param>
    /// <param name="failureKey">
    /// The stable name of the cause, when the pass reported one. The reason names the step that
    /// failed and can change between passes, so the key decides whether the failure is a repeat.
    /// </param>
    private void ReportFailure(Account account, string? reason, string? failureKey)
    {
        string message = string.IsNullOrWhiteSpace(reason) ? "the pass did not complete" : reason;
        FailureReportKind kind = _failures.Report(account.Id, failureKey ?? message, DateTimeOffset.UtcNow);

        if (kind == FailureReportKind.First)
        {
            MailBridgeLog.Error("Sync", "The synchronisation of " + account.Address + " stopped: " + message);
        }
        else if (kind == FailureReportKind.Repeat)
        {
            MailBridgeLog.Warn("Sync", "The synchronisation of " + account.Address + " is still stopped: " + message);
        }
    }

    /// <summary>Reports that a failing account works again.</summary>
    /// <param name="account">The account whose pass worked.</param>
    private void ReportRecovery(Account account)
    {
        if (_failures.Clear(account.Id))
        {
            MailBridgeLog.Info("Sync", "The synchronisation of " + account.Address + " is running again.");
        }
    }
}
