using System.Globalization;

namespace MailBridge.Core.Domain;

/// <summary>How faithfully a stored message represents what the provider holds.</summary>
public enum MessageFidelity
{
    /// <summary>The exact bytes the provider returned as an RFC 822 message.</summary>
    OriginalMime,

    /// <summary>The document was assembled from the provider's structured data.</summary>
    Reconstructed,
}

/// <summary>How far the ingest of a message has got.</summary>
public enum IngestState
{
    /// <summary>Listed by the provider. The content has not been fetched.</summary>
    Pending,

    /// <summary>The body is stored. Attachments may still be outstanding.</summary>
    BodyStored,

    /// <summary>The body is stored and at least one attachment is outstanding.</summary>
    AttachmentsPending,

    /// <summary>The body and every attachment are stored.</summary>
    Complete,

    /// <summary>The fetch failed. The reason is recorded and the message is retried.</summary>
    Failed,
}

/// <summary>A mail account the bridge manages.</summary>
/// <param name="Id">The internal identifier.</param>
/// <param name="DisplayName">The name shown in the dashboard.</param>
/// <param name="Address">The mail address of the account.</param>
/// <param name="ProviderId">The provider that serves the account.</param>
/// <param name="Enabled">Whether the account is synchronised at all.</param>
/// <param name="Paused">Whether the account is temporarily suspended by the operator.</param>
/// <param name="CreatedUtc">When the account was added.</param>
/// <param name="LastHumanLoginUtc">When a person last signed in to the provider for this account.</param>
/// <param name="LocalPasswordHash">The hash of the local protocol password, if one is set.</param>
/// <param name="LocalPasswordSalt">The salt used with <paramref name="LocalPasswordHash"/>.</param>
/// <param name="LocalPasswordIterations">The iteration count used with <paramref name="LocalPasswordHash"/>.</param>
public sealed record Account(
    Guid Id,
    string DisplayName,
    string Address,
    string ProviderId,
    bool Enabled,
    bool Paused,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? LastHumanLoginUtc,
    string? LocalPasswordHash,
    string? LocalPasswordSalt,
    int LocalPasswordIterations);

/// <summary>A mailbox folder belonging to an account.</summary>
/// <param name="Id">The internal identifier.</param>
/// <param name="AccountId">The account the folder belongs to.</param>
/// <param name="ProviderFolderId">The provider's own identifier for the folder.</param>
/// <param name="Name">The folder's display name.</param>
/// <param name="FullName">The folder's full path.</param>
/// <param name="Type">The provider's folder type, for example INBOX or USER_DEFINED.</param>
/// <param name="Flags">The provider's folder flags.</param>
/// <param name="SystemFolder">Whether the provider treats the folder as a system folder.</param>
/// <param name="Pop3Include">Whether the provider's own POP3 server would expose the folder.</param>
/// <param name="Virtual">Whether the folder is a virtual view rather than a stored one.</param>
/// <param name="ParentId">The parent folder, if any.</param>
/// <param name="UidValidity">The IMAP UID validity of the folder.</param>
/// <param name="UidNext">The next IMAP UID the folder will allocate.</param>
/// <param name="TotalMessages">The number of messages the provider reports in the folder, when it reports one.</param>
/// <param name="UnreadMessages">The number of unread messages the provider reports in the folder, when it reports one.</param>
public sealed record Folder(
    Guid Id,
    Guid AccountId,
    string ProviderFolderId,
    string Name,
    string FullName,
    string Type,
    IReadOnlyList<string> Flags,
    bool SystemFolder,
    bool Pop3Include,
    bool Virtual,
    Guid? ParentId,
    uint UidValidity,
    uint UidNext,
    int? TotalMessages = null,
    int? UnreadMessages = null);

/// <summary>A message in a folder.</summary>
/// <param name="Id">The internal, permanent identifier.</param>
/// <param name="AccountId">The account the message belongs to.</param>
/// <param name="FolderId">The folder the message is currently a member of.</param>
/// <param name="ProviderMessageId">The provider's own identifier for the message.</param>
/// <param name="LocalUid">The IMAP UID the message is served under.</param>
/// <param name="Subject">The subject.</param>
/// <param name="From">The sender.</param>
/// <param name="To">The recipients.</param>
/// <param name="Cc">The carbon copy recipients.</param>
/// <param name="Bcc">The blind carbon copy recipients.</param>
/// <param name="ReplyTo">The reply-to address.</param>
/// <param name="MessageIdHeader">The Message-ID header, when the provider exposes it.</param>
/// <param name="DateUtc">The date the provider reports.</param>
/// <param name="InternalDateUtc">The internal date, which IMAP clients use for ordering.</param>
/// <param name="SizeBytes">The size of the stored message.</param>
/// <param name="IsRead">Whether the message is read, as the provider last reported it.</param>
/// <param name="IsFlagged">Whether the message is flagged.</param>
/// <param name="PendingRead">A local read change not yet acknowledged by the provider.</param>
/// <param name="PendingFlagged">A local flag change not yet acknowledged by the provider.</param>
/// <param name="Ingest">How far the ingest has got.</param>
/// <param name="Fidelity">How faithfully the stored message represents the provider's copy.</param>
/// <param name="ContentHash">The SHA-256 of the stored bytes.</param>
/// <param name="Envelope">The precomputed IMAP envelope, as JSON.</param>
/// <param name="BodyStructure">The precomputed IMAP body structure, as JSON.</param>
/// <param name="IsLocallyDeleted">Whether the message is hidden locally by a tombstone.</param>
/// <param name="FirstSeenUtc">When the message was first stored.</param>
/// <param name="LastSeenUtc">When the message was last confirmed on the provider.</param>
public sealed record Message(
    Guid Id,
    Guid AccountId,
    Guid FolderId,
    string ProviderMessageId,
    uint LocalUid,
    string Subject,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string ReplyTo,
    string MessageIdHeader,
    DateTimeOffset DateUtc,
    DateTimeOffset InternalDateUtc,
    long SizeBytes,
    bool IsRead,
    bool IsFlagged,
    bool? PendingRead,
    bool? PendingFlagged,
    IngestState Ingest,
    MessageFidelity Fidelity,
    string ContentHash,
    string Envelope,
    string BodyStructure,
    bool IsLocallyDeleted,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc);

/// <summary>An attachment belonging to a message.</summary>
/// <param name="Id">The internal identifier.</param>
/// <param name="MessageId">The message the attachment belongs to.</param>
/// <param name="ProviderAttachmentId">The provider's own identifier.</param>
/// <param name="FileName">The file name.</param>
/// <param name="ContentType">The content type.</param>
/// <param name="SizeBytes">The size of the attachment.</param>
/// <param name="ContentId">The content identifier, for inline images.</param>
/// <param name="IsInline">Whether the attachment is an inline image.</param>
/// <param name="ContentHash">The SHA-256 of the stored bytes.</param>
public sealed record Attachment(
    Guid Id,
    Guid MessageId,
    string ProviderAttachmentId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string ContentId,
    bool IsInline,
    string ContentHash);

/// <summary>The state of a message waiting to be sent.</summary>
public enum OutgoingState
{
    /// <summary>Accepted into the queue and waiting.</summary>
    Pending,

    /// <summary>Being submitted to the provider.</summary>
    Processing,

    /// <summary>The provider accepted it.</summary>
    Submitted,

    /// <summary>A retry is scheduled.</summary>
    RetryScheduled,

    /// <summary>The provider needs the operator to authenticate again.</summary>
    AuthenticationRequired,

    /// <summary>The outcome is not known and the operator has to decide.</summary>
    Uncertain,

    /// <summary>It will never be sent.</summary>
    PermanentlyFailed,

    /// <summary>The operator cancelled it.</summary>
    Cancelled,
}

/// <summary>A message waiting to be sent through the provider.</summary>
/// <param name="Id">The internal identifier.</param>
/// <param name="AccountId">The account that will send it.</param>
/// <param name="From">The envelope sender.</param>
/// <param name="To">The envelope recipients.</param>
/// <param name="Cc">The carbon copy recipients.</param>
/// <param name="Bcc">The blind carbon copy recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="ContentHash">The SHA-256 of the stored message.</param>
/// <param name="SizeBytes">The size of the stored message.</param>
/// <param name="State">The state of the submission.</param>
/// <param name="Attempts">How many times it has been attempted.</param>
/// <param name="NextAttemptUtc">When the next attempt is due.</param>
/// <param name="CreatedUtc">When the message was accepted.</param>
/// <param name="LastError">The reason for the last failure.</param>
/// <param name="SubmissionId">The identifier used to reconcile an uncertain submission.</param>
public sealed record OutgoingMessage(
    Guid Id,
    Guid AccountId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string ContentHash,
    long SizeBytes,
    OutgoingState State,
    int Attempts,
    DateTimeOffset? NextAttemptUtc,
    DateTimeOffset CreatedUtc,
    string? LastError,
    string? SubmissionId);

/// <summary>An environment variable stored for one account, without its value.</summary>
/// <param name="Name">The variable name, upper-cased.</param>
/// <param name="Readable">Whether the stored value can be decrypted by this instance.</param>
/// <param name="UpdatedUtc">When the value was last set.</param>
public sealed record AccountEnvironmentEntry(string Name, bool Readable, DateTimeOffset UpdatedUtc);

/// <summary>A forwarding rule.</summary>
/// <param name="Id">The internal identifier.</param>
/// <param name="AccountId">The account the rule belongs to.</param>
/// <param name="Name">The name shown in the dashboard.</param>
/// <param name="Enabled">Whether the rule is active.</param>
/// <param name="Priority">The order the rules are evaluated in.</param>
/// <param name="ActivatedUtc">When the rule was activated. Messages received before this are not forwarded.</param>
/// <param name="Match">The conditions a message has to meet.</param>
/// <param name="Exclude">The conditions that stop a message being forwarded.</param>
/// <param name="Destinations">Where a matching message is sent.</param>
public sealed record ForwardingRule(
    Guid Id,
    Guid AccountId,
    string Name,
    bool Enabled,
    int Priority,
    DateTimeOffset ActivatedUtc,
    ForwardingMatch Match,
    ForwardingMatch Exclude,
    IReadOnlyList<ForwardingDestination> Destinations);

/// <summary>The conditions a message has to meet to be forwarded.</summary>
/// <param name="SenderAddresses">Sender addresses that match.</param>
/// <param name="SenderDomains">Sender domains that match.</param>
/// <param name="RecipientAddresses">Recipient addresses that match.</param>
/// <param name="SubjectContains">Text the subject must contain.</param>
/// <param name="HeaderContains">Header names and values that must be present.</param>
/// <param name="SourceFolders">Folders the message must come from.</param>
/// <param name="HasAttachments">Whether the message must have attachments.</param>
/// <param name="MinimumSizeBytes">The smallest message that matches.</param>
/// <param name="MaximumSizeBytes">The largest message that matches.</param>
/// <param name="ReceivedAfter">The earliest receive date that matches.</param>
/// <param name="ReceivedBefore">The latest receive date that matches.</param>
public sealed record ForwardingMatch(
    IReadOnlyList<string> SenderAddresses,
    IReadOnlyList<string> SenderDomains,
    IReadOnlyList<string> RecipientAddresses,
    IReadOnlyList<string> SubjectContains,
    IReadOnlyDictionary<string, string> HeaderContains,
    IReadOnlyList<string> SourceFolders,
    bool? HasAttachments,
    long? MinimumSizeBytes,
    long? MaximumSizeBytes,
    DateTimeOffset? ReceivedAfter,
    DateTimeOffset? ReceivedBefore);

/// <summary>Where a forwarded message is sent.</summary>
/// <param name="Id">The internal identifier.</param>
/// <param name="RuleId">The rule the destination belongs to.</param>
/// <param name="Address">The address to send to.</param>
/// <param name="Format">The format the message is sent in.</param>
/// <param name="RelayId">The external relay to use, or null for the account's own provider.</param>
public sealed record ForwardingDestination(
    Guid Id,
    Guid RuleId,
    string Address,
    ForwardingFormat Format,
    Guid? RelayId);

/// <summary>The format a forwarded message is sent in.</summary>
public enum ForwardingFormat
{
    /// <summary>The original message, with the sender rewritten and a reply-to that points back.</summary>
    OriginalSenderPreserved,

    /// <summary>The traditional forwarded message, with the original quoted.</summary>
    TraditionalForward,

    /// <summary>The original message attached as an EML file.</summary>
    AttachedEml,
}
