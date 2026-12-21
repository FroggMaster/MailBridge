using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailBridge.Providers.MailCom;

/// <summary>
/// Deserializes a header value that is normally an array of strings but may occasionally be a single string
/// or null. The provider serves the recipient headers as arrays in the single message response and
/// abbreviates some list views as strings.
/// </summary>
public sealed class StringListJsonConverter : JsonConverter<IReadOnlyList<string>>
{
    /// <inheritdoc />
    public override bool HandleNull => true;

    /// <inheritdoc />
    public override IReadOnlyList<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return [];
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? single = reader.GetString();
            return string.IsNullOrEmpty(single) ? [] : [single];
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected a string or an array of strings.");
        }

        List<string> values = [];
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return values;
            }

            if (reader.TokenType == JsonTokenType.String)
            {
                string? value = reader.GetString();
                if (!string.IsNullOrEmpty(value))
                {
                    values.Add(value);
                }
            }
            else if (reader.TokenType == JsonTokenType.Null)
            {
                continue;
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException("The array of strings did not end.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStartArray();
        if (value is not null)
        {
            foreach (string item in value)
            {
                writer.WriteStringValue(item);
            }
        }

        writer.WriteEndArray();
    }
}

/// <summary>Shared JSON settings for the mail.com provider models. Property names are matched case insensitively.</summary>
public static class MailComJson
{
    /// <summary>Gets the serializer options used for every mail.com model and request body.</summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Serializes a value using <see cref="Options"/>.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <returns>The JSON text.</returns>
    public static string Serialize<T>(T value)
    {
        return JsonSerializer.Serialize(value, Options);
    }

    /// <summary>Deserializes a value from UTF-8 JSON using <see cref="Options"/>.</summary>
    /// <typeparam name="T">The target type.</typeparam>
    /// <param name="utf8Json">The UTF-8 JSON bytes.</param>
    /// <returns>The value, or <see langword="null"/> when the input was <c>null</c>.</returns>
    public static T? Deserialize<T>(byte[] utf8Json)
    {
        return JsonSerializer.Deserialize<T>(utf8Json, Options);
    }

    /// <summary>Deserializes a value from JSON text using <see cref="Options"/>.</summary>
    /// <typeparam name="T">The target type.</typeparam>
    /// <param name="json">The JSON text.</param>
    /// <returns>The value, or <see langword="null"/> when the input was <c>null</c>.</returns>
    public static T? Deserialize<T>(string json)
    {
        return JsonSerializer.Deserialize<T>(json, Options);
    }
}

/// <summary>The folder list response, media type <c>application/vnd.ui.trinity.folders-v4+json</c>.</summary>
public sealed class MailComFolderListResponse
{
    /// <summary>Gets or sets the top level folders, which carry their children recursively.</summary>
    [JsonPropertyName("folders")]
    public IReadOnlyList<MailComFolder>? Folders { get; set; }

    /// <summary>Gets or sets the links object, which this adapter does not use.</summary>
    [JsonPropertyName("_links")]
    public JsonElement? Links { get; set; }
}

/// <summary>One folder entry, including its child folders.</summary>
public sealed class MailComFolder
{
    /// <summary>Gets or sets the provider's folder identifier. Virtual folders do not have one.</summary>
    [JsonPropertyName("folderIdentifier")]
    public string? FolderIdentifier { get; set; }

    /// <summary>Gets or sets the identifier of a virtual folder such as unread or favorites.</summary>
    [JsonPropertyName("virtualFolderIdentifier")]
    public string? VirtualFolderIdentifier { get; set; }

    /// <summary>Gets or sets the provider's quota object for the folder.</summary>
    [JsonPropertyName("quota")]
    public MailComFolderQuota? Quota { get; set; }

    /// <summary>Gets or sets the folder attributes.</summary>
    [JsonPropertyName("attribute")]
    public MailComFolderAttribute? Attribute { get; set; }

    /// <summary>Gets or sets the child folders.</summary>
    [JsonPropertyName("folders")]
    public IReadOnlyList<MailComFolder>? Folders { get; set; }

    /// <summary>Gets or sets the links object, which this adapter does not use.</summary>
    [JsonPropertyName("_links")]
    public JsonElement? Links { get; set; }
}

/// <summary>The quota block of one folder.</summary>
public sealed class MailComFolderQuota
{
    /// <summary>Gets or sets the bytes the folder uses.</summary>
    [JsonPropertyName("usedBytes")]
    public long? UsedBytes { get; set; }

    /// <summary>Gets or sets the number of messages in the folder.</summary>
    [JsonPropertyName("totalMessages")]
    public int? TotalMessages { get; set; }

    /// <summary>Gets or sets the number of unread messages in the folder.</summary>
    [JsonPropertyName("unreadMessages")]
    public int? UnreadMessages { get; set; }
}

/// <summary>The attributes of one folder.</summary>
public sealed class MailComFolderAttribute
{
    /// <summary>Gets or sets the display name.</summary>
    [JsonPropertyName("folderName")]
    public string? FolderName { get; set; }

    /// <summary>Gets or sets the full folder name.</summary>
    [JsonPropertyName("folderFullname")]
    public string? FolderFullname { get; set; }

    /// <summary>Gets or sets the provider's folder type, for example <c>INBOX</c> or <c>USER_DEFINED</c>.</summary>
    [JsonPropertyName("folderType")]
    public string? FolderType { get; set; }

    /// <summary>Gets or sets the provider's folder flags, for example <c>FIXED</c> and <c>STERILE</c>.</summary>
    [JsonPropertyName("flags")]
    public IReadOnlyList<string>? Flags { get; set; }

    /// <summary>Gets or sets whether the provider treats the folder as a system folder.</summary>
    [JsonPropertyName("systemFolder")]
    public bool SystemFolder { get; set; }

    /// <summary>Gets or sets whether the provider's own POP3 server exposes the folder.</summary>
    [JsonPropertyName("pop3Include")]
    public bool Pop3Include { get; set; }

    /// <summary>Gets or sets whether the folder is a virtual view rather than a stored folder.</summary>
    [JsonPropertyName("virtual")]
    public bool Virtual { get; set; }

    /// <summary>Gets or sets whether the folder allows subfolders.</summary>
    [JsonPropertyName("allowSubfolders")]
    public bool AllowSubfolders { get; set; }
}

/// <summary>The message list response, media type <c>application/vnd.1and1.mms.unified-maillist-v1+json</c>.</summary>
public sealed class MailComMailListResponse
{
    /// <summary>Gets or sets the message elements in the page.</summary>
    [JsonPropertyName("mailListElements")]
    public IReadOnlyList<MailComMailListElement>? MailListElements { get; set; }

    /// <summary>Gets or sets the provider's URI for the message list resource.</summary>
    [JsonPropertyName("mailsURI")]
    public string? MailsUri { get; set; }

    /// <summary>Gets or sets the total number of messages in the view.</summary>
    [JsonPropertyName("totalCount")]
    public int? TotalCount { get; set; }

    /// <summary>Gets or sets the number of unread messages in the view.</summary>
    [JsonPropertyName("unreadCount")]
    public int? UnreadCount { get; set; }
}

/// <summary>One element of the message list.</summary>
public sealed class MailComMailListElement
{
    /// <summary>Gets or sets the provider's element type.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>Gets or sets the message data.</summary>
    [JsonPropertyName("rawData")]
    public MailComMailData? RawData { get; set; }
}

/// <summary>
/// One message as the provider describes it, used both for a message list element's <c>rawData</c> and for
/// the single message <c>mailheader</c> response, media type <c>application/vnd.ui.trinity.message+json</c>.
/// </summary>
public sealed class MailComMailData
{
    /// <summary>Gets or sets the message attribute block.</summary>
    [JsonPropertyName("attribute")]
    public MailComMailAttribute? Attribute { get; set; }

    /// <summary>Gets or sets the structured headers.</summary>
    [JsonPropertyName("mailHeader")]
    public MailComMailHeader? MailHeader { get; set; }

    /// <summary>Gets or sets the provider's message security verdicts.</summary>
    [JsonPropertyName("security")]
    public MailComSecurity? Security { get; set; }

    /// <summary>Gets or sets the attachment collection.</summary>
    [JsonPropertyName("attachments")]
    public MailComAttachments? Attachments { get; set; }

    /// <summary>Gets or sets the URI of the message resource.</summary>
    [JsonPropertyName("mailURI")]
    public string? MailUri { get; set; }

    /// <summary>Gets or sets the URI of the message removal resource.</summary>
    [JsonPropertyName("removalUri")]
    public string? RemovalUri { get; set; }

    /// <summary>Gets or sets the URI of the message body resource.</summary>
    [JsonPropertyName("mailBodyURI")]
    public string? MailBodyUri { get; set; }

    /// <summary>Gets or sets the client metadata object, which this adapter does not interpret.</summary>
    [JsonPropertyName("mailClientMeta")]
    public JsonElement? MailClientMeta { get; set; }
}

/// <summary>The attributes of one message.</summary>
public sealed class MailComMailAttribute
{
    /// <summary>Gets or sets the provider's message identifier, which is scoped by the folder.</summary>
    [JsonPropertyName("mailIdentifier")]
    public string? MailIdentifier { get; set; }

    /// <summary>Gets or sets the size of the message in bytes, where the provider reports it.</summary>
    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>Gets or sets whether the message has display parts.</summary>
    [JsonPropertyName("hasDisplayParts")]
    public bool? HasDisplayParts { get; set; }

    /// <summary>Gets or sets whether the message has an HTML display part.</summary>
    [JsonPropertyName("hasHtmlDisplayPart")]
    public bool? HasHtmlDisplayPart { get; set; }

    /// <summary>Gets or sets whether the message has downloadable attachments.</summary>
    [JsonPropertyName("hasDownloadableAttachments")]
    public bool? HasDownloadableAttachments { get; set; }

    /// <summary>Gets or sets whether the message has a calendar related part.</summary>
    [JsonPropertyName("hasCalendarRelatedPart")]
    public bool? HasCalendarRelatedPart { get; set; }

    /// <summary>Gets or sets whether the message has a PGP public key part.</summary>
    [JsonPropertyName("hasPgpPubkeyPart")]
    public bool? HasPgpPubkeyPart { get; set; }

    /// <summary>Gets or sets whether the message is resent.</summary>
    [JsonPropertyName("resent")]
    public bool? Resent { get; set; }

    /// <summary>Gets or sets the folder URI.</summary>
    [JsonPropertyName("folderURI")]
    public string? FolderUri { get; set; }

    /// <summary>Gets or sets the folder identifier.</summary>
    [JsonPropertyName("folderIdentifier")]
    public string? FolderIdentifier { get; set; }

    /// <summary>Gets or sets the full folder name.</summary>
    [JsonPropertyName("fullFolderName")]
    public string? FullFolderName { get; set; }

    /// <summary>Gets or sets the folder type.</summary>
    [JsonPropertyName("folderType")]
    public string? FolderType { get; set; }

    /// <summary>Gets or sets the root folder type.</summary>
    [JsonPropertyName("rootFolderType")]
    public string? RootFolderType { get; set; }

    /// <summary>Gets or sets the internal date as epoch milliseconds.</summary>
    [JsonPropertyName("internalDate")]
    public long? InternalDate { get; set; }

    /// <summary>Gets or sets the malware state reported by the provider.</summary>
    [JsonPropertyName("malwareState")]
    public string? MalwareState { get; set; }

    /// <summary>Gets or sets whether the message was reported.</summary>
    [JsonPropertyName("reported")]
    public bool? Reported { get; set; }

    /// <summary>Gets or sets whether the message was delivered.</summary>
    [JsonPropertyName("delivered")]
    public bool? Delivered { get; set; }

    /// <summary>Gets or sets whether the message is flagged.</summary>
    [JsonPropertyName("flagged")]
    public bool? Flagged { get; set; }

    /// <summary>Gets or sets whether the message was forwarded.</summary>
    [JsonPropertyName("forwarded")]
    public bool? Forwarded { get; set; }

    /// <summary>Gets or sets whether the message is new, which the list view uses for an unread message.</summary>
    [JsonPropertyName("new")]
    public bool? New { get; set; }

    /// <summary>Gets or sets the read state, when the provider includes it on the message resource.</summary>
    [JsonPropertyName("read")]
    public bool? Read { get; set; }

    /// <summary>Gets or sets whether the message is a newsletter.</summary>
    [JsonPropertyName("newsletter")]
    public bool? Newsletter { get; set; }

    /// <summary>Gets or sets whether one click newsletter unsubscription is offered.</summary>
    [JsonPropertyName("oneClickNewsletterUnsubscription")]
    public bool? OneClickNewsletterUnsubscription { get; set; }

    /// <summary>Gets or sets the message properties object, which this adapter does not interpret.</summary>
    [JsonPropertyName("properties")]
    public JsonElement? Properties { get; set; }

    /// <summary>Gets or sets the raw IMAP tags the provider retains internally.</summary>
    [JsonPropertyName("rawImapTags")]
    public IReadOnlyList<string>? RawImapTags { get; set; }
}

/// <summary>The structured headers of one message.</summary>
public sealed class MailComMailHeader
{
    /// <summary>Gets or sets the message type.</summary>
    [JsonPropertyName("messageType")]
    public string? MessageType { get; set; }

    /// <summary>Gets or sets the sender.</summary>
    [JsonPropertyName("from")]
    public string? From { get; set; }

    /// <summary>Gets or sets the reply-to address.</summary>
    [JsonPropertyName("replyTo")]
    public string? ReplyTo { get; set; }

    /// <summary>Gets or sets the Message-ID header.</summary>
    [JsonPropertyName("messageId")]
    public string? MessageId { get; set; }

    /// <summary>Gets or sets the carbon copy recipients.</summary>
    [JsonPropertyName("cc")]
    [JsonConverter(typeof(StringListJsonConverter))]
    public IReadOnlyList<string>? Cc { get; set; }

    /// <summary>Gets or sets the blind carbon copy recipients.</summary>
    [JsonPropertyName("bcc")]
    [JsonConverter(typeof(StringListJsonConverter))]
    public IReadOnlyList<string>? Bcc { get; set; }

    /// <summary>Gets or sets the primary recipients.</summary>
    [JsonPropertyName("to")]
    [JsonConverter(typeof(StringListJsonConverter))]
    public IReadOnlyList<string>? To { get; set; }

    /// <summary>Gets or sets the subject.</summary>
    [JsonPropertyName("subject")]
    public string? Subject { get; set; }

    /// <summary>Gets or sets the message date as epoch milliseconds.</summary>
    [JsonPropertyName("date")]
    public long? Date { get; set; }

    /// <summary>Gets or sets the priority.</summary>
    [JsonPropertyName("priority")]
    public string? Priority { get; set; }

    /// <summary>Gets or sets the sensitivity.</summary>
    [JsonPropertyName("sensitivity")]
    public string? Sensitivity { get; set; }

    /// <summary>Gets or sets the disposition notification recipients.</summary>
    [JsonPropertyName("dispositionNotificationTo")]
    [JsonConverter(typeof(StringListJsonConverter))]
    public IReadOnlyList<string>? DispositionNotificationTo { get; set; }
}

/// <summary>The attachment collection of one message.</summary>
public sealed class MailComAttachments
{
    /// <summary>Gets or sets the URI of the attachment resource collection.</summary>
    [JsonPropertyName("attachmentsURI")]
    public string? AttachmentsUri { get; set; }

    /// <summary>Gets or sets the attachment entries.</summary>
    [JsonPropertyName("attachment")]
    public IReadOnlyList<MailComAttachment>? Attachment { get; set; }
}

/// <summary>One attachment entry of a message.</summary>
public sealed class MailComAttachment
{
    /// <summary>Gets or sets the provider's attachment identifier.</summary>
    [JsonPropertyName("identifier")]
    public string? Identifier { get; set; }

    /// <summary>Gets or sets the file name.</summary>
    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }

    /// <summary>Gets or sets the content type.</summary>
    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    /// <summary>Gets or sets the size in bytes.</summary>
    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>Gets or sets the estimated size in bytes, where the provider reports it instead of <c>size</c>.</summary>
    [JsonPropertyName("estimatedSize")]
    public long? EstimatedSize { get; set; }

    /// <summary>Gets or sets the content identifier, for inline images.</summary>
    [JsonPropertyName("contentId")]
    public string? ContentId { get; set; }

    /// <summary>Gets or sets whether the attachment is inline.</summary>
    [JsonPropertyName("inline")]
    public bool? Inline { get; set; }

    /// <summary>Gets or sets an absolute attachment URI, when the provider supplies one.</summary>
    [JsonPropertyName("attachmentURI")]
    public string? AttachmentUri { get; set; }

    /// <summary>Gets or sets the temporary URI factory the application uses for large attachments.</summary>
    [JsonPropertyName("temporaryURIfactoryURI")]
    public string? TemporaryUriFactoryUri { get; set; }
}

/// <summary>The provider's own security verdicts on one message.</summary>
public sealed class MailComSecurity
{
    /// <summary>Gets or sets the trust labels.</summary>
    [JsonPropertyName("trustLabels")]
    public IReadOnlyList<string>? TrustLabels { get; set; }

    /// <summary>Gets or sets whether the sender carries the provider's blue tick.</summary>
    [JsonPropertyName("isBlueTick")]
    public bool? IsBlueTick { get; set; }

    /// <summary>Gets or sets whether the provider authenticated the sender.</summary>
    [JsonPropertyName("senderAuthenticated")]
    public bool? SenderAuthenticated { get; set; }

    /// <summary>Gets or sets whether the provider trusts the sender.</summary>
    [JsonPropertyName("senderTrusted")]
    public bool? SenderTrusted { get; set; }

    /// <summary>Gets or sets whether the provider trusts the content.</summary>
    [JsonPropertyName("contentTrusted")]
    public bool? ContentTrusted { get; set; }

    /// <summary>Gets or sets the brand logo value, which this adapter does not interpret.</summary>
    [JsonPropertyName("brandLogo")]
    public JsonElement? BrandLogo { get; set; }
}

/// <summary>The message list request body, with the observed shape of section 8.3 of the live observations.</summary>
public sealed class MailComMailListRequest
{
    /// <summary>Gets or sets the advertising context block.</summary>
    [JsonPropertyName("aditionContext")]
    public MailComAditionContext AditionContext { get; set; } = new();

    /// <summary>Gets or sets the device context block.</summary>
    [JsonPropertyName("deviceContext")]
    public MailComDeviceContext DeviceContext { get; set; } = new();

    /// <summary>Gets or sets whether an ad blocker is active.</summary>
    [JsonPropertyName("adBlocker")]
    public bool AdBlocker { get; set; }

    /// <summary>Gets or sets the mailbox context block.</summary>
    [JsonPropertyName("mailboxContext")]
    public MailComMailboxContext MailboxContext { get; set; } = new();

    /// <summary>Gets or sets the user context block.</summary>
    [JsonPropertyName("userContext")]
    public MailComUserContext UserContext { get; set; } = new();
}

/// <summary>The advertising context block of the message list request.</summary>
public sealed class MailComAditionContext
{
    /// <summary>Gets or sets the brand, observed as <c>mailcom</c>.</summary>
    [JsonPropertyName("brand")]
    public string Brand { get; set; } = "mailcom";

    /// <summary>Gets or sets the category, observed as <c>mail</c>.</summary>
    [JsonPropertyName("category")]
    public string Category { get; set; } = "mail";

    /// <summary>Gets or sets the section that selects the folder view.</summary>
    [JsonPropertyName("section")]
    public string Section { get; set; } = MailComMailListRequestBuilder.SidebarSection;

    /// <summary>Gets or sets the tag identifier, observed as <c>inline</c> for the sidebar listing.</summary>
    [JsonPropertyName("tagid")]
    public string TagId { get; set; } = MailComMailListRequestBuilder.SidebarTagId;

    /// <summary>Gets or sets the layout class, observed as <c>b</c>.</summary>
    [JsonPropertyName("layoutclass")]
    public string LayoutClass { get; set; } = "b";
}

/// <summary>The device context block of the message list request.</summary>
public sealed class MailComDeviceContext
{
    /// <summary>Gets or sets the application descriptor.</summary>
    [JsonPropertyName("app")]
    public MailComDeviceAppContext App { get; set; } = new();

    /// <summary>Gets or sets the device class. The observed default uses <c>desktop</c>.</summary>
    [JsonPropertyName("deviceclass")]
    public string DeviceClass { get; set; } = "desktop";
}

/// <summary>The application descriptor inside the device context block.</summary>
public sealed class MailComDeviceAppContext
{
    /// <summary>Gets or sets the application name, observed as <c>browser</c>.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "browser";
}

/// <summary>The mailbox context block of the message list request.</summary>
public sealed class MailComMailboxContext
{
    /// <summary>Gets or sets the zero based page number.</summary>
    [JsonPropertyName("currentPage")]
    public int CurrentPage { get; set; }

    /// <summary>Gets or sets the number of visible messages.</summary>
    [JsonPropertyName("visibleMessages")]
    public int VisibleMessages { get; set; }
}

/// <summary>The empty user context object of the message list request.</summary>
public sealed class MailComUserContext
{
}

/// <summary>Builds the message list request bodies from the observed shape.</summary>
public static class MailComMailListRequestBuilder
{
    /// <summary>The section value used by the sidebar folder listing.</summary>
    public const string SidebarSection = "3c/folder";

    /// <summary>The tag identifier used by the sidebar folder listing.</summary>
    public const string SidebarTagId = "inline";

    /// <summary>Builds a sidebar message list request.</summary>
    /// <param name="page">The zero based page number.</param>
    /// <param name="visibleMessages">The number of visible messages.</param>
    /// <returns>The request body.</returns>
    public static MailComMailListRequest CreateSidebar(int page, int visibleMessages)
    {
        return Create(SidebarSection, SidebarTagId, page, visibleMessages);
    }

    /// <summary>Builds a message list request for a section and tag identifier.</summary>
    /// <param name="section">The section value that selects the folder view.</param>
    /// <param name="tagId">The tag identifier.</param>
    /// <param name="currentPage">The zero based page number.</param>
    /// <param name="visibleMessages">The number of visible messages.</param>
    /// <returns>The request body.</returns>
    public static MailComMailListRequest Create(string section, string tagId, int currentPage, int visibleMessages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);
        ArgumentException.ThrowIfNullOrWhiteSpace(tagId);
        return new MailComMailListRequest
        {
            AditionContext = new MailComAditionContext
            {
                Brand = "mailcom",
                Category = "mail",
                Section = section,
                TagId = tagId,
                LayoutClass = "b",
            },
            DeviceContext = new MailComDeviceContext
            {
                App = new MailComDeviceAppContext { Name = "browser" },
                DeviceClass = "desktop",
            },
            AdBlocker = false,
            MailboxContext = new MailComMailboxContext
            {
                CurrentPage = currentPage,
                VisibleMessages = visibleMessages,
            },
            UserContext = new MailComUserContext(),
        };
    }
}
