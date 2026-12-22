using MailBridge.Core.Domain;

namespace MailBridge.Storage;

/// <summary>
/// A message with a pending local state change, together with whether the provider has already
/// accepted that change and is only expected to echo it back.
/// </summary>
/// <param name="Message">The stored message.</param>
/// <param name="ReadPushed">Whether the current pending read value has been accepted by the provider.</param>
/// <param name="FlaggedPushed">Whether the current pending flagged value has been accepted by the provider.</param>
public sealed record PendingMessageState(Message Message, bool ReadPushed, bool FlaggedPushed);

/// <summary>
/// Tracks provider acceptance of pending local message-state changes so the synchronisation worker
/// neither repeats an accepted write on every pass nor lets a stale pending value hide a newer
/// provider state.
/// </summary>
public interface IPendingStateTrackingStore
{
    /// <summary>Lists the messages of an account with a pending read or flagged change, oldest first.</summary>
    /// <param name="accountId">The account whose messages are listed.</param>
    /// <param name="limit">The maximum number of messages.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The pending messages and whether each pending field was already accepted by the provider.</returns>
    Task<IReadOnlyList<PendingMessageState>> ListPendingMessageStatePushesAsync(
        Guid accountId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records that the provider accepted a pending value. The marker is only set while the stored
    /// pending value still equals the accepted value, so a newer local change is not marked as pushed.
    /// </summary>
    /// <param name="messageId">The message whose pending value was accepted.</param>
    /// <param name="readValue">The accepted read value, or null when no read change was pushed.</param>
    /// <param name="flaggedValue">The accepted flagged value, or null when no flag change was pushed.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True when at least one marker was recorded.</returns>
    Task<bool> MarkPendingStatePushedAsync(
        Guid messageId,
        bool? readValue,
        bool? flaggedValue,
        CancellationToken cancellationToken);
}
