using MailBridge.Core.Abstractions;

namespace MailBridge.Providers.MailCom;

/// <summary>Maps the provider's JSON models to the domain independent provider records.</summary>
internal static class ProviderModelMapper
{
    /// <summary>Flattens the recursive folder list into the provider folder records.</summary>
    /// <param name="response">The parsed folder list response.</param>
    /// <returns>The folders in the order the provider returned them, parents before children.</returns>
    public static IReadOnlyList<ProviderFolder> ToFolders(MailComFolderListResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Folders is null)
        {
            throw new MailComProviderChangedException("The mail.com folder list response did not contain a folders array.");
        }

        List<ProviderFolder> result = [];
        foreach (MailComFolder folder in response.Folders)
        {
            if (folder is not null)
            {
                AddFolder(folder, result);
            }
        }

        return result;
    }

    /// <summary>Maps one message model to the provider message record.</summary>
    /// <param name="data">The parsed message data.</param>
    /// <param name="fallbackFolderId">The folder identifier the request was made for, used when the message omits it.</param>
    /// <returns>The provider message.</returns>
    public static ProviderMessage ToMessage(MailComMailData data, string? fallbackFolderId)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Attribute is null)
        {
            throw new MailComProviderChangedException("A mail.com message did not contain an attribute block.");
        }

        MailComMailAttribute attribute = data.Attribute;
        if (string.IsNullOrWhiteSpace(attribute.MailIdentifier))
        {
            throw new MailComProviderChangedException("A mail.com message did not contain attribute.mailIdentifier.");
        }

        MailComMailHeader? header = data.MailHeader;
        DateTimeOffset? date = FromEpochMilliseconds(header?.Date);
        DateTimeOffset? internalDate = FromEpochMilliseconds(attribute.InternalDate);
        DateTimeOffset dateUtc = date ?? internalDate ?? DateTimeOffset.UnixEpoch;
        DateTimeOffset internalDateUtc = internalDate ?? dateUtc;

        IReadOnlyList<ProviderAttachment> attachments = ToAttachments(data);
        bool hasAttachments = (attribute.HasDownloadableAttachments ?? false) || attachments.Count > 0;
        bool isRead = attribute.Read ?? (attribute.New is bool isNew ? !isNew : false);

        // The provider exposes whether an HTML part exists but not whether a plain text alternative exists.
        // Reporting false is the honest value until a plain text body variant is observed.
        const bool HasPlainTextBody = false;

        return new ProviderMessage(
            attribute.MailIdentifier,
            attribute.FolderIdentifier ?? fallbackFolderId ?? string.Empty,
            header?.Subject ?? string.Empty,
            header?.From ?? string.Empty,
            header?.To ?? [],
            header?.Cc ?? [],
            header?.Bcc ?? [],
            header?.ReplyTo ?? string.Empty,
            header?.MessageId ?? string.Empty,
            dateUtc,
            internalDateUtc,
            attribute.Size ?? 0,
            isRead,
            attribute.Flagged ?? false,
            attribute.HasHtmlDisplayPart ?? false,
            HasPlainTextBody,
            hasAttachments,
            attribute.HasCalendarRelatedPart ?? false,
            attribute.HasPgpPubkeyPart ?? false,
            data.Security?.SenderAuthenticated ?? false,
            data.Security?.SenderTrusted ?? false,
            data.Security?.ContentTrusted ?? false,
            attachments);
    }

    /// <summary>Maps the attachment entries of a message.</summary>
    /// <param name="data">The parsed message data.</param>
    /// <returns>The attachments.</returns>
    public static IReadOnlyList<ProviderAttachment> ToAttachments(MailComMailData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        IReadOnlyList<MailComAttachment> source = data.Attachments?.Attachment ?? [];
        if (source.Count == 0)
        {
            return [];
        }

        List<ProviderAttachment> result = new(source.Count);
        foreach (MailComAttachment attachment in source)
        {
            if (attachment is null)
            {
                continue;
            }

            string identifier = !string.IsNullOrWhiteSpace(attachment.Identifier)
                ? attachment.Identifier
                : attachment.AttachmentUri ?? string.Empty;
            result.Add(new ProviderAttachment(
                identifier,
                attachment.FileName ?? string.Empty,
                string.IsNullOrWhiteSpace(attachment.ContentType) ? "application/octet-stream" : attachment.ContentType,
                attachment.Size ?? attachment.EstimatedSize ?? 0,
                attachment.ContentId ?? string.Empty,
                attachment.Inline ?? false));
        }

        return result;
    }

    /// <summary>Converts epoch milliseconds to a UTC timestamp, returning null for an absent or placeholder value.</summary>
    /// <param name="milliseconds">Epoch milliseconds.</param>
    /// <returns>The timestamp, or <see langword="null"/> when the value is absent, zero or negative.</returns>
    public static DateTimeOffset? FromEpochMilliseconds(long? milliseconds)
    {
        if (milliseconds is null || milliseconds.Value <= 0)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static void AddFolder(MailComFolder folder, List<ProviderFolder> result)
    {
        if (folder.Attribute is null)
        {
            throw new MailComProviderChangedException("A mail.com folder entry did not contain an attribute block.");
        }

        MailComFolderAttribute attribute = folder.Attribute;

        // Virtual views such as unread and favorites carry a virtualFolderIdentifier instead of a
        // folderIdentifier. They are kept so the folder list matches the provider's, and the sync engine
        // skips them because they are views over other folders.
        string? identifier = folder.FolderIdentifier;
        if (string.IsNullOrWhiteSpace(identifier) && attribute.Virtual)
        {
            identifier = folder.VirtualFolderIdentifier;
        }

        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new MailComProviderChangedException("A mail.com folder entry did not contain folderIdentifier.");
        }

        string name = attribute.FolderName ?? attribute.FolderFullname ?? string.Empty;
        string fullName = attribute.FolderFullname ?? name;
        MailComFolderQuota? quota = folder.Quota;

        result.Add(new ProviderFolder(
            identifier,
            name,
            fullName,
            attribute.FolderType ?? string.Empty,
            attribute.Flags ?? [],
            attribute.SystemFolder,
            attribute.Pop3Include,
            attribute.Virtual,
            quota?.UsedBytes,
            quota?.TotalMessages,
            quota?.UnreadMessages));

        if (folder.Folders is not null)
        {
            foreach (MailComFolder child in folder.Folders)
            {
                if (child is not null)
                {
                    AddFolder(child, result);
                }
            }
        }
    }
}
