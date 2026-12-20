using System.Globalization;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;

namespace MailBridge.Service;

/// <summary>
/// Works through the outgoing queue. A message is submitted through the provider transport of its account
/// and its state is recorded; an outcome that is not known is never retried automatically, because the
/// provider may already have sent it.
/// </summary>
internal sealed class OutgoingQueueWorker : BackgroundService
{
    private const int MaximumTemporaryAttempts = 5;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(15);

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

            Account? account = await _store.GetAccountAsync(message.AccountId, cancellationToken).ConfigureAwait(false);
            if (account is null)
            {
                await FailAsync(message, OutgoingState.PermanentlyFailed, "the account no longer exists", cancellationToken).ConfigureAwait(false);
                continue;
            }

            IProviderTransport? transport = _runtime.GetTransport(account);
            if (transport is null)
            {
                await FailAsync(message, OutgoingState.PermanentlyFailed, "no transport is registered for the account", cancellationToken).ConfigureAwait(false);
                continue;
            }

            await _store.UpdateOutgoingAsync(message with { State = OutgoingState.Processing }, cancellationToken).ConfigureAwait(false);

            try
            {
                byte[] content;
                await using (Stream stream = await _store.OpenOutgoingContentAsync(message, cancellationToken).ConfigureAwait(false))
                {
                    using MemoryStream buffer = new();
                    await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                    content = buffer.ToArray();
                }

                ProviderSubmissionResult result = await transport.SubmitAsync(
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

                await ApplyResultAsync(message, result, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                await FailAsync(message, OutgoingState.RetryScheduled, ex.Message, cancellationToken).ConfigureAwait(false);
                MailBridgeLog.Error("Queue", "The submission of queued message " + message.Id.ToString("N", CultureInfo.InvariantCulture) + " failed: " + ex.Message);
            }
        }
    }

    private async Task ApplyResultAsync(OutgoingMessage message, ProviderSubmissionResult result, CancellationToken cancellationToken)
    {
        string id = message.Id.ToString("N", CultureInfo.InvariantCulture);
        switch (result.Outcome)
        {
            case ProviderSubmissionOutcome.Accepted:
                await _store.UpdateOutgoingAsync(
                    message with { State = OutgoingState.Submitted, Attempts = message.Attempts + 1, LastError = null, NextAttemptUtc = null },
                    cancellationToken).ConfigureAwait(false);
                MailBridgeLog.Info("Queue", "The provider accepted queued message " + id + ".", new Dictionary<string, object?> { ["providerMessageId"] = result.ProviderMessageId });
                break;

            case ProviderSubmissionOutcome.Rejected:
                await FailAsync(message, OutgoingState.PermanentlyFailed, result.Reason ?? "the provider rejected the message", cancellationToken).ConfigureAwait(false);
                break;

            case ProviderSubmissionOutcome.AuthenticationRequired:
                await FailAsync(message, OutgoingState.AuthenticationRequired, result.Reason ?? "the provider needs the operator to authenticate again", cancellationToken).ConfigureAwait(false);
                break;

            case ProviderSubmissionOutcome.Uncertain:
                await FailAsync(message, OutgoingState.Uncertain, result.Reason ?? "the provider outcome is not known", cancellationToken).ConfigureAwait(false);
                MailBridgeLog.Warn("Queue", "The submission of queued message " + id + " is uncertain and was left for the operator.");
                break;

            case ProviderSubmissionOutcome.TemporarilyFailed:
            default:
                await FailAsync(message, OutgoingState.RetryScheduled, result.Reason ?? "the provider could not accept the message right now", cancellationToken).ConfigureAwait(false);
                break;
        }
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
