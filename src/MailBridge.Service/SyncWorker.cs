using System.Collections.Concurrent;
using System.Globalization;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Sync;

namespace MailBridge.Service;

/// <summary>
/// Runs the synchronisation loop. One pass covers every enabled account, one account at a time, and a
/// failure in one account never stops another. A pass that the provider's request budget cuts short is
/// retried after the interval with the same window, so no message is skipped.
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

        while (!stoppingToken.IsCancellationRequested)
        {
            (bool paused, TimeSpan? retryAfter) = (false, null);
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

            try
            {
                // A pass that paused because the request budget ran out resumes as soon as the budget says
                // the window has room again; a pass that completed waits the full interval. While a full
                // pass waits, the inbox alone is polled so new mail arrives sooner.
                double delaySeconds = paused
                    ? (retryAfter is { } waitSeconds ? Math.Clamp(waitSeconds.TotalSeconds + 1.0, 2.0, 300.0) : PausedRetrySeconds)
                    : Math.Max(5, _options.IntervalSeconds);
                DateTimeOffset nextPassUtc = DateTimeOffset.UtcNow.AddSeconds(delaySeconds);
                TimeSpan pollInterval = paused || _options.QuickPollSeconds <= 0
                    ? TimeSpan.Zero
                    : TimeSpan.FromSeconds(Math.Max(5, _options.QuickPollSeconds));

                while (true)
                {
                    TimeSpan remaining = nextPassUtc - DateTimeOffset.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    TimeSpan wait = pollInterval > TimeSpan.Zero && pollInterval < remaining ? pollInterval : remaining;
                    await Task.Delay(wait, stoppingToken).ConfigureAwait(false);
                    if (pollInterval <= TimeSpan.Zero || DateTimeOffset.UtcNow >= nextPassUtc)
                    {
                        continue;
                    }

                    try
                    {
                        (bool quickPaused, TimeSpan? quickRetryAfter) = await RunQuickPollOnceAsync(stoppingToken).ConfigureAwait(false);
                        if (quickPaused)
                        {
                            nextPassUtc = DateTimeOffset.UtcNow.AddSeconds(
                                Math.Clamp((quickRetryAfter ?? TimeSpan.FromSeconds(PausedRetrySeconds)).TotalSeconds + 1.0, 2.0, 300.0));
                            pollInterval = TimeSpan.Zero;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        MailBridgeLog.Error("Sync", "The quick poll failed: " + ex.Message);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        MailBridgeLog.Info("Sync", "The synchronisation worker stopped.");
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
    /// <returns>True when a scheduled, quick or manual pass holds the account's gate.</returns>
    public bool IsAccountPassRunning(Guid accountId)
    {
        return _accountGates.TryGetValue(accountId, out SemaphoreSlim? gate) && gate.CurrentCount == 0;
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
        SemaphoreSlim gate = _accountGates.GetOrAdd(account.Id, static _ => new SemaphoreSlim(1, 1));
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
                Quiet: quickFolders is not null);
            SyncResult result = await engine.RunAsync(
                account.Id,
                scope,
                cancellationToken,
                folder => _tracker.SetCurrentSyncFolder(account.Id, folder)).ConfigureAwait(false);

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
            _tracker.SetCurrentSyncFolder(account.Id, null);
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
        // The provider call is only an attempt. Pending values are deliberately retained until a
        // later provider listing echoes the requested state.
        IReadOnlyList<Message> pendingMessages = await _runtime.Store
            .ListPendingMessageStatesAsync(accountId, PendingStateBatchSize, cancellationToken)
            .ConfigureAwait(false);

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

        foreach (Message message in pendingMessages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (message.PendingRead is { } pendingRead)
            {
                attempted++;
                Record(await PushPendingStateMutationAsync(
                    accountId,
                    message,
                    "read",
                    pendingRead,
                    token => transport.SetReadStateAsync(accountId, message.ProviderMessageId, pendingRead, token),
                    cancellationToken).ConfigureAwait(false));
            }

            if (message.PendingFlagged is { } pendingFlagged)
            {
                attempted++;
                Record(await PushPendingStateMutationAsync(
                    accountId,
                    message,
                    "flagged",
                    pendingFlagged,
                    token => transport.SetFlaggedStateAsync(accountId, message.ProviderMessageId, pendingFlagged, token),
                    cancellationToken).ConfigureAwait(false));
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
