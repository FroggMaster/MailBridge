using System.Globalization;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MimeKit;

namespace MailBridge.Service;

/// <summary>
/// Works through the outgoing queue. A message is submitted through the provider transport of its account
/// and its state is recorded; an outcome that is not known is never retried automatically, because the
/// provider may already have sent it.
/// </summary>
internal sealed class OutgoingQueueWorker : BackgroundService
{
    private const int MaximumTemporaryAttempts = 5;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(3);

    private readonly IMailStore _store;
    private readonly RuntimeState _runtime;

    public OutgoingQueueWorker(IMailStore store, RuntimeState runtime)
    {
        _store = store;
        _runtime = runtime;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        MailBridgeLog.Info("Queue", "The outgoing queue worker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                MailBridgeLog.Error("Queue", "The outgoing queue pass failed: " + ex.Message);
            }

            try
            {
                await Task.Delay(IdleDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        MailBridgeLog.Info("Queue", "The outgoing queue worker stopped.");
    }

    private async Task ProcessOnceAsync(CancellationToken cancellationToken)
    {
        await RecoverStrandedProcessingAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<OutgoingMessage> pending = await _store.ListOutgoingAsync(OutgoingState.Pending, 10, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<OutgoingMessage> retrying = await _store.ListOutgoingAsync(OutgoingState.RetryScheduled, 10, cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        foreach (OutgoingMessage message in pending.Concat(retrying))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (message.State == OutgoingState.RetryScheduled && message.NextAttemptUtc is { } due && due > now)
            {
                continue;
            }

            await ProcessMessageAsync(message, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Marks messages that were left in <see cref="OutgoingState.Processing"/> as uncertain. Only one
    /// worker runs per store and it processes messages one at a time, so any Processing row at the start
    /// of a pass belongs to a submission that was interrupted before its outcome was recorded. The
    /// provider may already have sent it, so it is never retried automatically.
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    private async Task RecoverStrandedProcessingAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            IReadOnlyList<OutgoingMessage> stranded = await _store
                .ListOutgoingAsync(OutgoingState.Processing, 100, cancellationToken)
                .ConfigureAwait(false);
            if (stranded.Count == 0)
            {
                return;
            }

            foreach (OutgoingMessage message in stranded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                const string reason = "the service stopped while the message was being submitted; the provider outcome is not known";
                await FailAsync(message, OutgoingState.Uncertain, reason, cancellationToken).ConfigureAwait(false);
                MailBridgeLog.Warn(
                    "Queue",
                    "Queued message " + message.Id.ToString("N", CultureInfo.InvariantCulture)
                    + " was left in processing and is now uncertain; it was not retried automatically.");
            }
        }
    }

    private async Task ProcessMessageAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        Account? account = await _store.GetAccountAsync(message.AccountId, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            await FailAsync(message, OutgoingState.PermanentlyFailed, "the account no longer exists", cancellationToken).ConfigureAwait(false);
            return;
        }

        IProviderTransport? transport = _runtime.GetTransport(account);
        if (transport is null)
        {
            await FailAsync(message, OutgoingState.PermanentlyFailed, "no transport is registered for the account", cancellationToken).ConfigureAwait(false);
            return;
        }

        OutgoingMessage processing = message with { State = OutgoingState.Processing };
        await _store.UpdateOutgoingAsync(processing, cancellationToken).ConfigureAwait(false);

        byte[] content;
        try
        {
            await using Stream stream = await _store.OpenOutgoingContentAsync(processing, cancellationToken).ConfigureAwait(false);
            using MemoryStream buffer = new();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            content = buffer.ToArray();
        }
        catch (OperationCanceledException)
        {
            // The provider has not been contacted yet, so restoring the previous state cannot send twice.
            await TryRestoreBeforeSubmissionAsync(message).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await FailAsync(processing, OutgoingState.RetryScheduled, ex.Message, cancellationToken).ConfigureAwait(false);
            MailBridgeLog.Error(
                "Queue",
                "The submission of queued message " + message.Id.ToString("N", CultureInfo.InvariantCulture) + " failed: " + ex.Message);
            return;
        }

        ProviderSubmissionResult result;
        try
        {
            result = await transport.SubmitAsync(
                account.Id,
                new ProviderOutgoingMessage(
                    message.SubmissionId ?? message.Id.ToString("N", CultureInfo.InvariantCulture),
                    message.From,
                    message.To,
                    message.Cc,
                    message.Bcc,
                    message.Subject,
                    content),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancellation can happen after the provider received the message. The outcome is unknown,
            // so never schedule a retry automatically.
            await TryMarkUncertainAsync(
                processing,
                "the submission was interrupted before the provider outcome was known").ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            // A transport exception can occur after the provider accepted the message. Retrying would
            // risk sending it twice, so the message is handed to the operator as uncertain instead.
            await TryMarkUncertainAsync(processing, ex.Message).ConfigureAwait(false);
            MailBridgeLog.Warn(
                "Queue",
                "The submission of queued message " + message.Id.ToString("N", CultureInfo.InvariantCulture)
                + " failed without a provider outcome; the message was marked uncertain and was not retried automatically: " + ex.Message);
            return;
        }

        await ApplyResultAsync(processing, content, result, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryRestoreBeforeSubmissionAsync(OutgoingMessage original)
    {
        try
        {
            await _store.UpdateOutgoingAsync(original, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MailBridgeLog.Error(
                "Queue",
                "Queued message " + original.Id.ToString("N", CultureInfo.InvariantCulture)
                + " could not be returned to its previous state after cancellation; it will be recovered on the next pass: " + ex.Message);
        }
    }

    private async Task TryMarkUncertainAsync(OutgoingMessage message, string reason)
    {
        try
        {
            await FailAsync(message, OutgoingState.Uncertain, reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MailBridgeLog.Error(
                "Queue",
                "Queued message " + message.Id.ToString("N", CultureInfo.InvariantCulture)
                + " could not be marked uncertain; it will be recovered on the next pass: " + ex.Message);
        }
    }

    private async Task ApplyResultAsync(OutgoingMessage message, byte[] content, ProviderSubmissionResult result, CancellationToken cancellationToken)
    {
        string id = message.Id.ToString("N", CultureInfo.InvariantCulture);
        switch (result.Outcome)
        {
            case ProviderSubmissionOutcome.Accepted:
                await _store.UpdateOutgoingAsync(
                    message with { State = OutgoingState.Submitted, Attempts = message.Attempts + 1, LastError = null, NextAttemptUtc = null },
                    CancellationToken.None).ConfigureAwait(false);
                MailBridgeLog.Info("Queue", "The provider accepted queued message " + id + ".", new Dictionary<string, object?> { ["providerMessageId"] = result.ProviderMessageId });
                try
                {
                    await AdoptAppendedCopyAsync(message, content, result.ProviderMessageId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The message is already recorded as accepted, so a late bookkeeping failure must
                    // never turn it into a retryable failure.
                    MailBridgeLog.Warn(
                        "Queue",
                        "The appended Sent copy of accepted message " + id + " could not be adopted: " + ex.Message);
                }

                break;

            case ProviderSubmissionOutcome.Rejected:
                await FailAsync(message, OutgoingState.PermanentlyFailed, result.Reason ?? "the provider rejected the message", CancellationToken.None).ConfigureAwait(false);
                break;

            case ProviderSubmissionOutcome.AuthenticationRequired:
                await FailAsync(message, OutgoingState.AuthenticationRequired, result.Reason ?? "the provider needs the operator to authenticate again", CancellationToken.None).ConfigureAwait(false);
                break;

            case ProviderSubmissionOutcome.Uncertain:
                await FailAsync(message, OutgoingState.Uncertain, result.Reason ?? "the provider outcome is not known", CancellationToken.None).ConfigureAwait(false);
                MailBridgeLog.Warn("Queue", "The submission of queued message " + id + " is uncertain and was left for the operator.");
                break;

            case ProviderSubmissionOutcome.TemporarilyFailed:
            default:
                await FailAsync(message, OutgoingState.RetryScheduled, result.Reason ?? "the provider could not accept the message right now", CancellationToken.None).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// Hands the provider's Sent message identifier to the copy the mail client appended for this
    /// message, so the synchronisation updates that copy instead of adding a second one. The copy is
    /// hidden when the provider's copy is already stored.
    /// </summary>
    /// <param name="outgoing">The message the provider accepted.</param>
    /// <param name="content">The submitted message, whose Message-ID the appended copy carries.</param>
    /// <param name="providerMessageId">The provider's identifier for the message in its Sent folder.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    private async Task AdoptAppendedCopyAsync(
        OutgoingMessage outgoing,
        byte[] content,
        string? providerMessageId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providerMessageId))
        {
            return;
        }

        string messageId;
        try
        {
            using MimeMessage parsed = MimeMessage.Load(new MemoryStream(content, writable: false));
            messageId = NormalizeMessageId(parsed.MessageId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }

        if (messageId.Length == 0)
        {
            return;
        }

        IReadOnlyList<Folder> folders = await _store.ListFoldersAsync(outgoing.AccountId, cancellationToken).ConfigureAwait(false);
        Folder? sent = folders.FirstOrDefault(static folder =>
            string.Equals(folder.Type, "SENT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(folder.Name, "Sent", StringComparison.OrdinalIgnoreCase));
        if (sent is null)
        {
            return;
        }

        IReadOnlyList<Message> messages = await _store.ListMessagesAsync(sent.Id, cancellationToken).ConfigureAwait(false);
        Message? copy = null;
        foreach (Message candidate in messages)
        {
            if (candidate.ProviderMessageId.StartsWith("append.", StringComparison.Ordinal)
                && string.Equals(NormalizeMessageId(candidate.MessageIdHeader), messageId, StringComparison.OrdinalIgnoreCase))
            {
                copy = candidate;
                break;
            }
        }

        if (copy is null)
        {
            return;
        }

        Message? providerCopy = await _store.FindMessageAsync(sent.Id, providerMessageId, cancellationToken).ConfigureAwait(false);
        if (providerCopy is not null)
        {
            // The synchronisation already stored the provider's copy; hide the local one.
            await _store.UpdateMessageAsync(copy with { IsLocallyDeleted = true }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _store.UpdateMessageAsync(copy with { ProviderMessageId = providerMessageId }, cancellationToken).ConfigureAwait(false);
        MailBridgeLog.Info(
            "Queue",
            "The appended Sent copy of message " + outgoing.Id.ToString("N", CultureInfo.InvariantCulture)
            + " now carries the provider's message identifier.");
    }

    private static string NormalizeMessageId(string? messageId)
    {
        return (messageId ?? string.Empty).Trim().Trim('<', '>');
    }

    private Task FailAsync(OutgoingMessage message, OutgoingState target, string reason, CancellationToken cancellationToken)
    {
        int attempts = message.Attempts + 1;
        OutgoingState state = target == OutgoingState.RetryScheduled && attempts >= MaximumTemporaryAttempts
            ? OutgoingState.PermanentlyFailed
            : target;
        DateTimeOffset? nextAttempt = state == OutgoingState.RetryScheduled
            ? DateTimeOffset.UtcNow.AddMinutes(Math.Min(60, Math.Pow(2, attempts)))
            : null;

        return _store.UpdateOutgoingAsync(
            message with { State = state, Attempts = attempts, NextAttemptUtc = nextAttempt, LastError = reason },
            cancellationToken);
    }
}
