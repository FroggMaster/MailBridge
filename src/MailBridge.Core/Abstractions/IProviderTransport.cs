using MailBridge.Core.Domain;

namespace MailBridge.Core.Abstractions;

/// <summary>How a transport can reach the mailbox behind an account.</summary>
public interface IProviderTransport
{
    /// <summary>The stable identifier of the transport, for example <c>mailcom-web</c>.</summary>
    string TransportId { get; }

    /// <summary>Whether the transport can serve this account at all.</summary>
    Task<bool> IsAvailableAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Lists the folders of the mailbox.</summary>
    Task<IReadOnlyList<ProviderFolder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Lists a page of messages in a folder.</summary>
    Task<ProviderMessagePage> ListMessagesAsync(Guid accountId, string providerFolderId, string? continuationToken, int limit, CancellationToken cancellationToken);

    /// <summary>Fetches the headers and the structure of one message.</summary>
    Task<ProviderMessage?> GetMessageAsync(Guid accountId, string providerFolderId, string providerMessageId, CancellationToken cancellationToken);

    /// <summary>Fetches the body of one message as the provider renders it.</summary>
    Task<ProviderBody?> GetBodyAsync(Guid accountId, string providerMessageId, CancellationToken cancellationToken);

    /// <summary>Fetches one attachment.</summary>
    Task<ProviderAttachmentData?> GetAttachmentAsync(Guid accountId, string providerMessageId, string providerAttachmentId, CancellationToken cancellationToken);

    /// <summary>Sets the read state of a message.</summary>
    Task SetReadStateAsync(Guid accountId, string providerMessageId, bool isRead, CancellationToken cancellationToken);

    /// <summary>Sets the flagged state of a message.</summary>
    Task SetFlaggedStateAsync(Guid accountId, string providerMessageId, bool isFlagged, CancellationToken cancellationToken);

    /// <summary>Submits a message through the provider.</summary>
    Task<ProviderSubmissionResult> SubmitAsync(Guid accountId, ProviderOutgoingMessage message, CancellationToken cancellationToken);
}

/// <summary>A folder as the provider describes it.</summary>
/// <param name="ProviderFolderId">The provider's identifier.</param>
/// <param name="Name">The display name.</param>
/// <param name="FullName">The full path.</param>
/// <param name="Type">The provider's folder type.</param>
/// <param name="Flags">The provider's folder flags.</param>
/// <param name="SystemFolder">Whether the provider treats it as a system folder.</param>
/// <param name="Pop3Include">Whether the provider's own POP3 server would expose it.</param>
/// <param name="Virtual">Whether it is a virtual view rather than a stored folder.</param>
/// <param name="QuotaUsedBytes">The bytes used, where the provider reports them.</param>
/// <param name="TotalMessages">The number of messages, where the provider reports them.</param>
/// <param name="UnreadMessages">The number of unread messages, where the provider reports them.</param>
public sealed record ProviderFolder(
    string ProviderFolderId,
    string Name,
    string FullName,
    string Type,
    IReadOnlyList<string> Flags,
    bool SystemFolder,
    bool Pop3Include,
    bool Virtual,
    long? QuotaUsedBytes,
    int? TotalMessages,
    int? UnreadMessages);

/// <summary>A message as the provider describes it.</summary>
/// <param name="ProviderMessageId">The provider's identifier.</param>
/// <param name="ProviderFolderId">The folder the message is in.</param>
/// <param name="Subject">The subject.</param>
/// <param name="From">The sender.</param>
/// <param name="To">The recipients.</param>
/// <param name="Cc">The carbon copy recipients.</param>
/// <param name="Bcc">The blind carbon copy recipients.</param>
/// <param name="ReplyTo">The reply-to address.</param>
/// <param name="MessageIdHeader">The Message-ID header.</param>
/// <param name="DateUtc">The date the provider reports.</param>
/// <param name="InternalDateUtc">The internal date.</param>
/// <param name="SizeBytes">The size the provider reports.</param>
/// <param name="IsRead">Whether the provider considers it read.</param>
/// <param name="IsFlagged">Whether the provider considers it flagged.</param>
/// <param name="HasHtmlBody">Whether the provider holds an HTML rendering.</param>
/// <param name="HasPlainTextBody">Whether the provider holds a plain text alternative.</param>
/// <param name="HasAttachments">Whether the message has attachments.</param>
/// <param name="HasCalendarPart">Whether the message has a calendar part.</param>
/// <param name="HasPgpPart">Whether the message has a PGP part.</param>
/// <param name="SenderAuthenticated">The provider's verdict on the sender.</param>
/// <param name="SenderTrusted">The provider's verdict on the sender.</param>
/// <param name="ContentTrusted">The provider's verdict on the content.</param>
/// <param name="Attachments">The attachments the message carries.</param>
public sealed record ProviderMessage(
    string ProviderMessageId,
    string ProviderFolderId,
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
    bool HasHtmlBody,
    bool HasPlainTextBody,
    bool HasAttachments,
    bool HasCalendarPart,
    bool HasPgpPart,
    bool SenderAuthenticated,
    bool SenderTrusted,
    bool ContentTrusted,
    IReadOnlyList<ProviderAttachment> Attachments);

/// <summary>An attachment as the provider describes it.</summary>
/// <param name="ProviderAttachmentId">The provider's identifier.</param>
/// <param name="FileName">The file name.</param>
/// <param name="ContentType">The content type.</param>
/// <param name="SizeBytes">The size.</param>
/// <param name="ContentId">The content identifier, for inline images.</param>
/// <param name="IsInline">Whether it is an inline image.</param>
public sealed record ProviderAttachment(
    string ProviderAttachmentId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string ContentId,
    bool IsInline);

/// <summary>A page of messages from the provider.</summary>
/// <param name="Messages">The messages in the page.</param>
/// <param name="ContinuationToken">The token that continues the listing, or null at the end.</param>
/// <param name="TotalCount">The total number of messages, where the provider reports it.</param>
/// <param name="UnreadCount">The number of unread messages, where the provider reports it.</param>
public sealed record ProviderMessagePage(
    IReadOnlyList<ProviderMessage> Messages,
    string? ContinuationToken,
    int? TotalCount,
    int? UnreadCount);

/// <summary>The body of a message, as the provider renders it.</summary>
/// <param name="Html">The HTML rendering.</param>
/// <param name="PlainText">The plain text rendering, when the provider offers one.</param>
public sealed record ProviderBody(string Html, string? PlainText);

/// <summary>The bytes of an attachment.</summary>
/// <param name="FileName">The file name.</param>
/// <param name="ContentType">The content type.</param>
/// <param name="Content">The bytes.</param>
public sealed record ProviderAttachmentData(string FileName, string ContentType, byte[] Content);

/// <summary>A message to be sent through the provider.</summary>
/// <param name="SubmissionId">The identifier used to reconcile the submission.</param>
/// <param name="From">The envelope sender.</param>
/// <param name="To">The envelope recipients.</param>
/// <param name="Cc">The carbon copy recipients.</param>
/// <param name="Bcc">The blind carbon copy recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Content">The complete message, as MIME bytes.</param>
public sealed record ProviderOutgoingMessage(
    string SubmissionId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    byte[] Content);

/// <summary>What the provider said about a submission.</summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="ProviderMessageId">The provider's identifier of the sent message, when it gave one.</param>
/// <param name="Reason">The reason, when the outcome is a failure.</param>
public sealed record ProviderSubmissionResult(
    ProviderSubmissionOutcome Outcome,
    string? ProviderMessageId,
    string? Reason);

/// <summary>The outcomes a submission can have.</summary>
public enum ProviderSubmissionOutcome
{
    /// <summary>The provider accepted the message.</summary>
    Accepted,

    /// <summary>The provider refused the message permanently.</summary>
    Rejected,

    /// <summary>The provider needs the operator to authenticate again.</summary>
    AuthenticationRequired,

    /// <summary>The outcome is not known.</summary>
    Uncertain,

    /// <summary>The failure may be temporary.</summary>
    TemporarilyFailed,
}
