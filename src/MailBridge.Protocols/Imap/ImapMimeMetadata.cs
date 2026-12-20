using System.Text;
using System.Text.Json;
using MimeKit;

namespace MailBridge.Protocols.Imap;

/// <summary>
/// Builds the Envelope and BodyStructure JSON documents for a message a client APPENDs. The shapes are the ones
/// documented by <see cref="ImapEnvelopeFormatter"/> and <see cref="ImapBodyStructureFormatter"/>.
/// </summary>
internal static class ImapMimeMetadata
{
    /// <summary>Builds the envelope and body structure JSON for a parsed message.</summary>
    /// <param name="message">The parsed message.</param>
    /// <param name="fallbackDate">The date to use when the message has no Date header.</param>
    /// <returns>The serialized envelope JSON and body structure JSON.</returns>
    public static (string EnvelopeJson, string BodyStructureJson) Build(MimeMessage message, DateTimeOffset fallbackDate)
    {
        Dictionary<string, object?> envelope = BuildEnvelope(message, fallbackDate);
        Dictionary<string, object?> body = message.Body is null
            ? BuildFallbackBody(0)
            : BuildPart(message.Body);
        return (JsonSerializer.Serialize(envelope), JsonSerializer.Serialize(body));
    }

    private static Dictionary<string, object?> BuildEnvelope(MimeMessage message, DateTimeOffset fallbackDate)
    {
        DateTimeOffset date = message.Date;
        if (date == default || date == DateTimeOffset.MinValue)
        {
            date = fallbackDate;
        }

        List<string> from = ConvertAddresses(message.From);
        List<string> sender = ConvertSingleAddress(message.Sender);
        List<string> replyTo = ConvertAddresses(message.ReplyTo);
        return new Dictionary<string, object?>
        {
            ["date"] = ImapEnvelopeFormatter.FormatDate(date),
            ["subject"] = message.Subject ?? string.Empty,
            ["from"] = from,
            ["sender"] = sender.Count > 0 ? sender : from,
            ["replyTo"] = replyTo.Count > 0 ? replyTo : from,
            ["to"] = ConvertAddresses(message.To),
            ["cc"] = ConvertAddresses(message.Cc),
            ["bcc"] = ConvertAddresses(message.Bcc),
            ["inReplyTo"] = string.IsNullOrEmpty(message.InReplyTo) ? null : message.InReplyTo,
            ["messageId"] = string.IsNullOrEmpty(message.MessageId) ? null : message.MessageId,
        };
    }

    private static List<string> ConvertAddresses(InternetAddressList? addresses)
    {
        List<string> result = [];
        if (addresses is null)
        {
            return result;
        }

        foreach (InternetAddress address in addresses)
        {
            if (address is MailboxAddress mailbox)
            {
                if (!string.IsNullOrEmpty(mailbox.Name))
                {
                    result.Add(mailbox.Name + " <" + mailbox.Address + ">");
                }
                else if (!string.IsNullOrEmpty(mailbox.Address))
                {
                    result.Add(mailbox.Address);
                }
            }
            else
            {
                string text = address.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    private static List<string> ConvertSingleAddress(MailboxAddress? address)
    {
        if (address is null || string.IsNullOrEmpty(address.Address))
        {
            return [];
        }

        return [string.IsNullOrEmpty(address.Name) ? address.Address : address.Name + " <" + address.Address + ">"];
    }

    private static Dictionary<string, object?> BuildPart(MimeEntity entity)
    {
        Dictionary<string, object?> result = new();
        if (entity is Multipart multipart)
        {
            result["type"] = "MULTIPART";
            result["subtype"] = multipart.ContentType.MediaSubtype.ToUpperInvariant();
            result["params"] = ConvertParameters(multipart.ContentType.Parameters);
            result["disposition"] = ConvertDisposition(multipart.ContentDisposition);
            List<Dictionary<string, object?>> parts = [];
            for (int i = 0; i < multipart.Count; i++)
            {
                parts.Add(BuildPart(multipart[i]));
            }

            result["parts"] = parts;
            return result;
        }

        if (entity is MessagePart messagePart)
        {
            MimeMessage? embedded = messagePart.Message;
            result["type"] = "MESSAGE";
            result["subtype"] = "RFC822";
            result["params"] = ConvertParameters(messagePart.ContentType.Parameters);
            result["id"] = string.IsNullOrEmpty(entity.ContentId) ? null : entity.ContentId;
            result["description"] = null;
            result["encoding"] = "7BIT";
            result["size"] = GetMessageSize(embedded);
            result["disposition"] = ConvertDisposition(messagePart.ContentDisposition);
            result["envelope"] = embedded is null ? null : BuildEnvelope(embedded, DateTimeOffset.UtcNow);
            result["body"] = embedded?.Body is null ? BuildFallbackBody(0) : BuildPart(embedded.Body);
            result["lines"] = 1L;
            return result;
        }

        if (entity is MimePart part)
        {
            string type = part.ContentType.MediaType.ToUpperInvariant();
            result["type"] = type;
            result["subtype"] = part.ContentType.MediaSubtype.ToUpperInvariant();
            result["params"] = ConvertParameters(part.ContentType.Parameters);
            result["id"] = string.IsNullOrEmpty(part.ContentId) ? null : part.ContentId;
            result["description"] = part.ContentDescription;
            result["encoding"] = MapEncoding(part.ContentTransferEncoding);
            result["size"] = GetContentSize(part);
            result["disposition"] = ConvertDisposition(part.ContentDisposition);
            if (type == "TEXT" && part is TextPart textPart)
            {
                result["lines"] = CountLines(textPart.Text);
            }
            else if (type == "TEXT")
            {
                result["lines"] = 1L;
            }

            return result;
        }

        result["type"] = "APPLICATION";
        result["subtype"] = "OCTET-STREAM";
        result["encoding"] = "BASE64";
        result["size"] = 0L;
        result["lines"] = 0L;
        return result;
    }

    private static Dictionary<string, object?> BuildFallbackBody(long size)
    {
        return new Dictionary<string, object?>
        {
            ["type"] = "TEXT",
            ["subtype"] = "PLAIN",
            ["params"] = new Dictionary<string, object?> { ["charset"] = "utf-8" },
            ["encoding"] = "7BIT",
            ["size"] = size,
            ["lines"] = 1L,
        };
    }

    private static Dictionary<string, object?>? ConvertParameters(ParameterList? parameters)
    {
        if (parameters is null)
        {
            return null;
        }

        Dictionary<string, object?> result = new(StringComparer.Ordinal);
        foreach (Parameter parameter in parameters)
        {
            if (!string.IsNullOrEmpty(parameter.Name))
            {
                result[parameter.Name] = parameter.Value ?? string.Empty;
            }
        }

        return result.Count == 0 ? null : result;
    }

    private static Dictionary<string, object?>? ConvertDisposition(ContentDisposition? disposition)
    {
        if (disposition is null || string.IsNullOrEmpty(disposition.Disposition))
        {
            return null;
        }

        return new Dictionary<string, object?>
        {
            ["type"] = disposition.Disposition,
            ["params"] = ConvertParameters(disposition.Parameters),
        };
    }

    private static string MapEncoding(ContentEncoding encoding)
    {
        return encoding switch
        {
            ContentEncoding.SevenBit => "7BIT",
            ContentEncoding.EightBit => "8BIT",
            ContentEncoding.Binary => "BINARY",
            ContentEncoding.Base64 => "BASE64",
            ContentEncoding.QuotedPrintable => "QUOTED-PRINTABLE",
            _ => "7BIT",
        };
    }

    private static long GetMessageSize(MimeMessage? message)
    {
        if (message is null)
        {
            return 0;
        }

        using MemoryStream stream = new();
        message.WriteTo(stream);
        return stream.Length;
    }

    private static long GetContentSize(MimePart part)
    {
        try
        {
            Stream? stream = part.Content?.Stream;
            if (stream is not null && stream.CanSeek)
            {
                return stream.Length;
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (NotSupportedException)
        {
        }

        if (part is TextPart textPart)
        {
            return Encoding.UTF8.GetByteCount(textPart.Text ?? string.Empty);
        }

        return 0;
    }

    private static long CountLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        long lines = 1;
        foreach (char character in text)
        {
            if (character == '\n')
            {
                lines++;
            }
        }

        return lines;
    }
}
