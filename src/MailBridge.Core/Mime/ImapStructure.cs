using System.Globalization;
using System.Text;
using MimeKit;

namespace MailBridge.Core.Mime;

/// <summary>
/// Builds the IMAP envelope and body structure literals from a stored message.
/// </summary>
/// <remarks>
/// The protocol servers need these for every fetch, and parsing the message every time would be slow
/// on a large mailbox. The literals are therefore computed once, when the message is stored, and kept on
/// the message row. They are stored as the exact text the protocol sends, so there is no interpretation
/// step and no chance of the two disagreeing. The shapes follow RFC 3501 sections 7.4.2 (ENVELOPE) and
/// 7.4.2 (BODYSTRUCTURE).
/// </remarks>
public static class ImapStructure
{
    /// <summary>Builds the IMAP envelope literal of a message from its stored headers.</summary>
    /// <param name="date">The date, in RFC 5322 form.</param>
    /// <param name="subject">The subject.</param>
    /// <param name="from">The sender.</param>
    /// <param name="to">The recipients.</param>
    /// <param name="cc">The carbon copy recipients.</param>
    /// <param name="bcc">The blind carbon copy recipients.</param>
    /// <param name="replyTo">The reply-to address.</param>
    /// <param name="messageId">The Message-ID header.</param>
    /// <returns>The envelope literal, for example <c>("date" "subject" (("name" NIL "user" "host")) ...)</c>.</returns>
    public static string BuildEnvelope(
        string date,
        string subject,
        string from,
        IReadOnlyList<string> to,
        IReadOnlyList<string> cc,
        IReadOnlyList<string> bcc,
        string replyTo,
        string messageId)
    {
        StringBuilder builder = new();
        builder.Append('(');
        builder.Append(Quote(date));
        builder.Append(' ');
        builder.Append(Quote(subject));
        builder.Append(' ');
        builder.Append(AddressList(from));
        builder.Append(' ');
        builder.Append(AddressList(from));
        builder.Append(' ');
        builder.Append(AddressList(replyTo));
        builder.Append(' ');
        builder.Append(AddressList(to));
        builder.Append(' ');
        builder.Append(AddressList(cc));
        builder.Append(' ');
        builder.Append(AddressList(bcc));
        builder.Append(" NIL");
        builder.Append(' ');
        builder.Append(Quote(messageId));
        builder.Append(')');
        return builder.ToString();
    }

    /// <summary>Builds an IMAP address list literal from plain addresses.</summary>
    /// <param name="addresses">The addresses, which may carry a display name.</param>
    /// <returns>The literal, for example <c>((NIL NIL "user" "host"))</c>, or <c>NIL</c> when there are none.</returns>
    public static string AddressList(IReadOnlyList<string> addresses)
    {
        if (addresses is null || addresses.Count == 0)
        {
            return "NIL";
        }

        StringBuilder builder = new();
        builder.Append('(');
        bool first = true;
        foreach (string address in addresses)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                continue;
            }

            if (!first)
            {
                builder.Append(' ');
            }

            first = false;
            builder.Append(SingleAddress(address.Trim()));
        }

        builder.Append(')');
        return first ? "NIL" : builder.ToString();
    }

    /// <summary>Builds the IMAP address list literal of one address, which may carry a display name.</summary>
    /// <param name="address">The address, for example <c>Name &lt;user@host&gt;</c> or <c>user@host</c>.</param>
    /// <returns>The literal, for example <c>((NIL NIL "user" "host"))</c>, or <c>NIL</c> when it is empty.</returns>
    public static string AddressList(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return "NIL";
        }

        return "(" + SingleAddress(address.Trim()) + ")";
    }

    /// <summary>
    /// Builds one IMAP address, which is a display name, an at list, a local part and a host.
    /// </summary>
    private static string SingleAddress(string address)
    {
        string name = string.Empty;
        string addressPart = address;

        int open = addressPart.IndexOf('<');
        int close = addressPart.IndexOf('>');
        if (open >= 0 && close > open)
        {
            name = addressPart[..open].Trim().Trim('"');
            addressPart = addressPart[(open + 1)..close].Trim();
        }

        string mailbox = addressPart;
        string host = string.Empty;
        int at = addressPart.LastIndexOf('@');
        if (at > 0)
        {
            mailbox = addressPart[..at];
            host = addressPart[(at + 1)..];
        }

        StringBuilder builder = new();
        builder.Append('(');
        builder.Append(Quote(name));
        builder.Append(" NIL ");
        builder.Append(string.IsNullOrEmpty(mailbox) ? "NIL" : QuoteString(mailbox));
        builder.Append(' ');
        builder.Append(string.IsNullOrEmpty(host) ? "NIL" : QuoteString(host));
        builder.Append(')');
        return builder.ToString();
    }

    /// <summary>Builds the IMAP body structure literal of a message.</summary>
    /// <param name="mime">The message bytes.</param>
    /// <returns>The body structure literal, for example <c>("TEXT" "PLAIN" ("CHARSET" "UTF-8") NIL NIL "7BIT" 12 1 NIL NIL NIL)</c>.</returns>
    public static string BuildBodyStructure(byte[] mime)
    {
        ArgumentNullException.ThrowIfNull(mime);
        MimeMessage message = Parse(mime);
        return message.Body is null
            ? "(\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"7BIT\" 0 0 NIL NIL NIL)"
            : BuildPart(message.Body);
    }

    private static string BuildPart(MimeEntity entity)
    {
        if (entity is Multipart multipart)
        {
            // body-type-mpart = 1*body SP media-subtype [SP body-ext-mpart]
            StringBuilder parts = new();
            parts.Append('(');
            foreach (MimeEntity child in multipart)
            {
                parts.Append(BuildPart(child));
            }

            parts.Append(' ').Append(QuoteString(multipart.ContentType.MediaSubtype.ToUpperInvariant()));
            parts.Append(' ').Append(Parameters(multipart.ContentType.Parameters));
            parts.Append(' ').Append(Disposition(multipart.ContentDisposition));
            parts.Append(" NIL");
            parts.Append(')');
            return parts.ToString();
        }

        string mediaType = entity.ContentType.MediaType.ToUpperInvariant();
        string mediaSubtype = entity.ContentType.MediaSubtype.ToUpperInvariant();
        byte[] content = ReadContent(entity);
        string encoding = EncodingOf(entity);

        StringBuilder builder = new();
        builder.Append('(');
        builder.Append(QuoteString(mediaType));
        builder.Append(' ');
        builder.Append(QuoteString(mediaSubtype));
        builder.Append(' ');
        builder.Append(Parameters(entity.ContentType.Parameters));
        builder.Append(" NIL NIL ");
        builder.Append(QuoteString(encoding));
        builder.Append(' ');
        builder.Append(content.LongLength.ToString(CultureInfo.InvariantCulture));

        if (string.Equals(mediaType, "TEXT", StringComparison.Ordinal))
        {
            // body-type-text = media-text SP body-fields SP body-fld-lines
            builder.Append(' ');
            builder.Append(CountLines(content).ToString(CultureInfo.InvariantCulture));
        }
        else if (string.Equals(mediaType, "MESSAGE", StringComparison.Ordinal)
            && string.Equals(mediaSubtype, "RFC822", StringComparison.Ordinal))
        {
            // body-type-msg = media-message SP body-fields SP envelope SP body SP body-fld-lines
            builder.Append(' ');
            try
            {
                MimeMessage nested = MimeMessage.Load(new MemoryStream(content, writable: false));
                builder.Append(BuildEnvelope(
                    nested.Date == DateTimeOffset.MinValue ? string.Empty : nested.Date.ToString("r", CultureInfo.InvariantCulture),
                    nested.Subject ?? string.Empty,
                    FirstAddress(nested.From),
                    AddressTexts(nested.To),
                    AddressTexts(nested.Cc),
                    AddressTexts(nested.Bcc),
                    FirstAddress(nested.ReplyTo),
                    nested.MessageId ?? string.Empty));
                builder.Append(' ');
                builder.Append(nested.Body is null
                    ? "(\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"7BIT\" 0 0 NIL NIL NIL)"
                    : BuildPart(nested.Body));
                builder.Append(' ');
                builder.Append(CountLines(content).ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is FormatException or IOException)
            {
                builder.Append("NIL NIL 0");
            }
        }

        // body-ext-1part = body-fld-md5 [SP body-fld-dsp [SP body-fld-lang]]
        builder.Append(" NIL ");
        builder.Append(Disposition(entity.ContentDisposition));
        builder.Append(" NIL");
        builder.Append(')');
        return builder.ToString();
    }

    private static string Parameters(ParameterList? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return "NIL";
        }

        StringBuilder builder = new();
        builder.Append('(');
        bool first = true;
        foreach (MimeKit.Parameter parameter in parameters)
        {
            if (!first)
            {
                builder.Append(' ');
            }

            first = false;
            builder.Append(QuoteString(parameter.Name.ToUpperInvariant()));
            builder.Append(' ');
            builder.Append(QuoteString(parameter.Value ?? string.Empty));
        }

        builder.Append(')');
        return builder.ToString();
    }

    private static string Disposition(ContentDisposition? disposition)
    {
        if (disposition is null || string.IsNullOrEmpty(disposition.Disposition))
        {
            return "NIL";
        }

        return "(" + QuoteString(disposition.Disposition.ToLowerInvariant()) + " " + Parameters(disposition.Parameters) + ")";
    }

    private static byte[] ReadContent(MimeEntity entity)
    {
        if (entity is not MimePart part || part.Content is null)
        {
            return [];
        }

        using MemoryStream buffer = new();
        try
        {
            part.Content.WriteTo(buffer);
        }
        catch (Exception ex) when (ex is IOException or FormatException)
        {
            return [];
        }

        return buffer.ToArray();
    }

    private static string EncodingOf(MimeEntity entity)
    {
        if (entity is not MimePart part)
        {
            return "7BIT";
        }

        return part.ContentTransferEncoding switch
        {
            ContentEncoding.SevenBit => "7BIT",
            ContentEncoding.EightBit => "8BIT",
            ContentEncoding.Binary => "BINARY",
            ContentEncoding.Base64 => "BASE64",
            ContentEncoding.QuotedPrintable => "QUOTED-PRINTABLE",
            ContentEncoding.UUEncode => "X-UUENCODE",
            _ => "7BIT",
        };
    }

    private static int CountLines(byte[] content)
    {
        if (content.Length == 0)
        {
            return 0;
        }

        int lines = 0;
        foreach (byte value in content)
        {
            if (value == (byte)'\n')
            {
                lines++;
            }
        }

        if (content[^1] != (byte)'\n')
        {
            lines++;
        }

        return lines;
    }

    private static string FirstAddress(InternetAddressList list)
    {
        foreach (InternetAddress address in list)
        {
            if (address is MailboxAddress mailbox)
            {
                return mailbox.ToString();
            }
        }

        return string.Empty;
    }

    private static IReadOnlyList<string> AddressTexts(InternetAddressList list)
    {
        List<string> result = [];
        foreach (InternetAddress address in list)
        {
            result.Add(address.ToString());
        }

        return result;
    }

    private static string Quote(string value)
    {
        return string.IsNullOrEmpty(value) ? "NIL" : QuoteString(value);
    }

    private static string QuoteString(string value)
    {
        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static MimeMessage Parse(byte[] mime)
    {
        try
        {
            return MimeMessage.Load(new MemoryStream(mime, writable: false));
        }
        catch (FormatException)
        {
            // A stored message that cannot be parsed still has to be servable, so it is described as a
            // single opaque text part rather than failing the fetch.
            return new MimeMessage();
        }
        catch (IOException)
        {
            return new MimeMessage();
        }
    }
}
