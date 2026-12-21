using System.Globalization;
using System.Text;
using MimeKit;
using MimeKit.IO;

namespace MailBridge.Core.Mime;

/// <summary>An attachment to be placed in a reconstructed message.</summary>
/// <param name="FileName">The file name.</param>
/// <param name="ContentType">The content type.</param>
/// <param name="Content">The bytes.</param>
/// <param name="ContentId">The content identifier, for inline images.</param>
/// <param name="IsInline">Whether it is an inline image.</param>
public sealed record MimeAttachment(
    string FileName,
    string ContentType,
    byte[] Content,
    string? ContentId = null,
    bool IsInline = false);

/// <summary>Everything needed to rebuild a message as MIME.</summary>
/// <param name="MessageId">The Message-ID header.</param>
/// <param name="From">The sender.</param>
/// <param name="To">The recipients.</param>
/// <param name="Cc">The carbon copy recipients.</param>
/// <param name="Bcc">The blind carbon copy recipients. They are recorded but not written to the headers.</param>
/// <param name="ReplyTo">The reply-to address.</param>
/// <param name="Subject">The subject.</param>
/// <param name="DateUtc">The date the provider reports.</param>
/// <param name="HtmlBody">The HTML body, as the provider renders it.</param>
/// <param name="PlainTextBody">The plain text body, when the provider offers one.</param>
/// <param name="Attachments">The attachments.</param>
/// <param name="ProviderId">The provider that produced the message.</param>
/// <param name="ProviderMessageId">The provider's identifier for the message.</param>
/// <param name="CapturedAtUtc">When the content was captured.</param>
public sealed record MimeBuilderInput(
    string MessageId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string ReplyTo,
    string Subject,
    DateTimeOffset DateUtc,
    byte[] HtmlBody,
    byte[]? PlainTextBody,
    IReadOnlyList<MimeAttachment> Attachments,
    string ProviderId,
    string ProviderMessageId,
    DateTimeOffset CapturedAtUtc);

/// <summary>Rebuilds a message as RFC 822 from the provider's structured data.</summary>
/// <remarks>
/// The provider serves the body as HTML and the headers as a structured object, not as an original
/// message. This turns that back into a MIME document a mail client can read.
/// <para>
/// The blind carbon copy recipients are deliberately not written to the headers. A message that is
/// served from the archive would otherwise disclose them to every recipient who reads the copy.
/// </para>
/// </remarks>
public static class MimeBuilder
{
    /// <summary>Builds the message and returns its bytes.</summary>
    public static byte[] Build(MimeBuilderInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        MimeMessage message = new()
        {
            Subject = input.Subject ?? string.Empty,
            MessageId = string.IsNullOrWhiteSpace(input.MessageId)
                ? BuildMessageId(input.ProviderId, input.ProviderMessageId)
                : input.MessageId,
            Date = input.DateUtc.UtcDateTime,
        };

        if (!string.IsNullOrWhiteSpace(input.From))
        {
            message.From.Add(MailboxAddress.Parse(PossiblyQuote(input.From)));
        }

        foreach (string recipient in input.To)
        {
            if (!string.IsNullOrWhiteSpace(recipient))
            {
                message.To.Add(MailboxAddress.Parse(PossiblyQuote(recipient)));
            }
        }

        foreach (string recipient in input.Cc)
        {
            if (!string.IsNullOrWhiteSpace(recipient))
            {
                message.Cc.Add(MailboxAddress.Parse(PossiblyQuote(recipient)));
            }
        }

        if (!string.IsNullOrWhiteSpace(input.ReplyTo))
        {
            message.ReplyTo.Add(MailboxAddress.Parse(PossiblyQuote(input.ReplyTo)));
        }

        bool hasPlain = input.PlainTextBody is { Length: > 0 };
        bool hasHtml = input.HtmlBody is { Length: > 0 };

        MimeEntity body;
        if (hasPlain && hasHtml)
        {
            Multipart alternative = new("alternative");
            alternative.Add(new TextPart("plain") { Text = Encoding.UTF8.GetString(input.PlainTextBody!) });
            alternative.Add(new TextPart("html") { Text = Encoding.UTF8.GetString(input.HtmlBody!) });
            body = alternative;
        }
        else if (hasHtml)
        {
            body = new TextPart("html") { Text = Encoding.UTF8.GetString(input.HtmlBody!) };
        }
        else
        {
            body = new TextPart("plain") { Text = hasPlain ? Encoding.UTF8.GetString(input.PlainTextBody!) : string.Empty };
        }

        if (input.Attachments.Count > 0)
        {
            Multipart mixed = new("mixed");
            mixed.Add(body);

            foreach (MimeAttachment attachment in input.Attachments)
            {
                MimePart part = CreateAttachmentPart(attachment);
                part.ContentDisposition = new ContentDisposition(
                    attachment.IsInline ? ContentDisposition.Inline : ContentDisposition.Attachment);
                part.FileName = attachment.FileName;
                string? contentId = attachment.ContentId?.Trim();
                if (!string.IsNullOrEmpty(contentId))
                {
                    // The provider reports an empty or bare content id; MimeKit requires a msg-id form.
                    if (contentId.StartsWith('<') && contentId.EndsWith('>') && contentId.Contains('@'))
                    {
                        part.ContentId = contentId;
                    }
                    else
                    {
                        string inner = contentId.Trim('<', '>');
                        part.ContentId = inner.Contains('@') ? "<" + inner + ">" : "<" + inner + "@mailbridge.local>";
                    }
                }

                part.Content = new MimeContent(new MemoryStream(attachment.Content, writable: false));
                mixed.Add(part);
            }

            body = mixed;
        }

        message.Body = body;

        message.Headers.Remove("Bcc");

        message.Headers.Add("X-MailBridge-Fidelity", "reconstructed");
        message.Headers.Add("X-MailBridge-Provider", input.ProviderId);
        message.Headers.Add("X-MailBridge-Provider-Message-Id", input.ProviderMessageId);
        message.Headers.Add("X-MailBridge-Source", "web");
        message.Headers.Add(
            "X-MailBridge-Captured-At",
            input.CapturedAtUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

        using MemoryStream stream = new();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    private static MimePart CreateAttachmentPart(MimeAttachment attachment)
    {
        string raw = (attachment.ContentType ?? string.Empty).Trim();
        string mediaType = "application";
        string mediaSubtype = "octet-stream";

        if (raw.Length > 0)
        {
            // The provider reports a full media type such as "application/pdf" or "text/plain; charset=utf-8".
            if (MimeKit.ContentType.TryParse(raw, out MimeKit.ContentType? parsed) && parsed is not null)
            {
                mediaType = parsed.MediaType;
                mediaSubtype = parsed.MediaSubtype;
            }
            else
            {
                int slash = raw.IndexOf('/');
                if (slash > 0 && slash < raw.Length - 1)
                {
                    mediaType = raw[..slash].Trim();
                    mediaSubtype = raw[(slash + 1)..].Trim();
                }
            }
        }

        if (!IsToken(mediaType) || !IsToken(mediaSubtype))
        {
            mediaType = "application";
            mediaSubtype = "octet-stream";
        }

        return new MimePart(mediaType.ToLowerInvariant(), mediaSubtype.ToLowerInvariant());
    }

    private static bool IsToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (c is <= ' ' or >= (char)127 || c is '(' or ')' or '<' or '>' or '@' or ',' or ';' or ':' or '\\' or '"' or '/' or '[' or ']' or '?' or '=')
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildMessageId(string providerId, string providerMessageId)
    {
        string id = string.IsNullOrWhiteSpace(providerMessageId) ? Guid.NewGuid().ToString("N") : providerMessageId;
        return $"<mailcom.{id}@{providerId}.mailbridge.local>";
    }

    /// <summary>
    /// Quotes an address that the provider may have returned in a display name form, so that parsing it
    /// does not fail on a stray character.
    /// </summary>
    private static string PossiblyQuote(string address)
    {
        string trimmed = address.Trim();
        if (trimmed.Contains('"'))
        {
            return trimmed;
        }

        int open = trimmed.IndexOf('<');
        int close = trimmed.IndexOf('>');
        if (open > 0 && close > open)
        {
            string name = trimmed[..open].Trim();
            string addressPart = trimmed[open..];
            return $"\"{name.Replace("\"", "'")}\" {addressPart}";
        }

        return trimmed;
    }
}
