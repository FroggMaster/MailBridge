using System.Globalization;
using System.Text.Json;
using MailBridge.Core.Domain;
using MimeKit;

namespace MailBridge.Protocols.Imap;

/// <summary>
/// Formats the precomputed IMAP ENVELOPE stored on a message row. The stored JSON shape is deliberately small:
/// <code>
/// {
///   "date": "Tue, 01 Jan 2024 12:00:00 +0000",
///   "subject": "Subject text",
///   "from": ["Display Name &lt;local@domain&gt;", "other@domain"],
///   "sender": ["..."],
///   "replyTo": ["..."],
///   "to": ["..."],
///   "cc": ["..."],
///   "bcc": ["..."],
///   "inReplyTo": "&lt;parent@id&gt;",
///   "messageId": "&lt;id@host&gt;"
/// }
/// </code>
/// Each address entry is a single RFC 5322 address string. The <c>sender</c> and <c>replyTo</c> lists default to
/// <c>from</c> when absent; any missing or null nstring is emitted as NIL. When the JSON is empty or malformed the
/// envelope is derived from the message metadata columns instead, never by parsing the payload.
/// </summary>
internal static class ImapEnvelopeFormatter
{
    private sealed class EnvelopeData
    {
        public string? Date { get; init; }

        public string? Subject { get; init; }

        public List<string> From { get; init; } = [];

        public List<string> Sender { get; init; } = [];

        public List<string> ReplyTo { get; init; } = [];

        public List<string> To { get; init; } = [];

        public List<string> Cc { get; init; } = [];

        public List<string> Bcc { get; init; } = [];

        public string? InReplyTo { get; init; }

        public string? MessageId { get; init; }
    }

    /// <summary>Writes the ENVELOPE for a stored message.</summary>
    /// <param name="output">The response writer.</param>
    /// <param name="message">The message metadata.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the envelope has been written.</returns>
    public static async Task WriteAsync(ImapOutput output, Message message, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(message.Envelope))
        {
            string stored = message.Envelope.Trim();
            if (stored.StartsWith('('))
            {
                await output.WriteAsync(stored, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(stored);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    EnvelopeData data = ReadData(document.RootElement, message);
                    await WriteDataAsync(output, data, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            catch (JsonException)
            {
            }
        }

        await WriteDataAsync(output, ReadData(default, message), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes an embedded ENVELOPE from a JSON object, as stored in a message/rfc822 body structure.</summary>
    /// <param name="output">The response writer.</param>
    /// <param name="envelope">The JSON envelope object.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the envelope has been written.</returns>
    public static Task WriteElementAsync(ImapOutput output, JsonElement envelope, CancellationToken cancellationToken)
    {
        EnvelopeData data = envelope.ValueKind == JsonValueKind.Object ? ReadData(envelope, null) : new EnvelopeData();
        return WriteDataAsync(output, data, cancellationToken);
    }

    private static EnvelopeData ReadData(JsonElement root, Message? fallback)
    {
        List<string> fallbackFrom = [];
        if (fallback is not null && !string.IsNullOrWhiteSpace(fallback.From))
        {
            fallbackFrom.Add(fallback.From);
        }

        List<string> fallbackReplyTo = fallback is not null && !string.IsNullOrWhiteSpace(fallback.ReplyTo)
            ? [fallback.ReplyTo]
            : [.. fallbackFrom];
        List<string> from = TryGetAddressList(root, "from") ?? fallbackFrom;
        List<string> sender = TryGetAddressList(root, "sender") ?? [.. from];
        List<string> replyTo = TryGetAddressList(root, "replyTo") ?? (fallbackReplyTo.Count > 0 ? [.. fallbackReplyTo] : [.. from]);
        List<string> to = TryGetAddressList(root, "to") ?? BuildFallbackList(fallback?.To);
        List<string> cc = TryGetAddressList(root, "cc") ?? BuildFallbackList(fallback?.Cc);
        List<string> bcc = TryGetAddressList(root, "bcc") ?? BuildFallbackList(fallback?.Bcc);

        string? date = TryGetString(root, "date") ?? (fallback is null ? null : FormatDate(fallback.DateUtc));
        string? subject = root.ValueKind == JsonValueKind.Object && TryGetProperty(root, "subject", out _)
            ? TryGetString(root, "subject")
            : fallback?.Subject;
        string? inReplyTo = TryGetString(root, "inReplyTo");
        string? messageId = TryGetProperty(root, "messageId", out _)
            ? TryGetString(root, "messageId")
            : NullIfEmpty(fallback?.MessageIdHeader);

        return new EnvelopeData
        {
            Date = date,
            Subject = subject,
            From = from,
            Sender = sender,
            ReplyTo = replyTo,
            To = to,
            Cc = cc,
            Bcc = bcc,
            InReplyTo = inReplyTo,
            MessageId = messageId,
        };
    }

    private static async Task WriteDataAsync(ImapOutput output, EnvelopeData data, CancellationToken cancellationToken)
    {
        await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(data.Date, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(data.Subject, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteAddressListAsync(output, data.From, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteAddressListAsync(output, data.Sender, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteAddressListAsync(output, data.ReplyTo, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteAddressListAsync(output, data.To, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteAddressListAsync(output, data.Cc, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteAddressListAsync(output, data.Bcc, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(data.InReplyTo, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(data.MessageId, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteAddressListAsync(ImapOutput output, List<string> addresses, CancellationToken cancellationToken)
    {
        if (addresses.Count == 0)
        {
            await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
        bool first = true;
        foreach (string address in addresses)
        {
            if (!first)
            {
                await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            }

            first = false;
            string? name = null;
            string addressPart = address.Trim();
            if (MailboxAddress.TryParse(address, out MailboxAddress? mailbox) && mailbox is not null)
            {
                name = string.IsNullOrEmpty(mailbox.Name) ? null : mailbox.Name;
                addressPart = mailbox.Address;
            }

            int at = addressPart.LastIndexOf('@');
            string localPart = at > 0 ? addressPart[..at] : addressPart;
            string host = at > 0 && at + 1 < addressPart.Length ? addressPart[(at + 1)..] : string.Empty;

            await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
            await output.WriteNStringAsync(name, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(" NIL ", cancellationToken).ConfigureAwait(false);
            await output.WriteNStringAsync(localPart, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await output.WriteNStringAsync(host, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
        }

        await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
    }

    private static List<string>? TryGetAddressList(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !TryGetProperty(root, name, out JsonElement element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        return ReadAddressList(element);
    }

    private static List<string> ReadAddressList(JsonElement element)
    {
        List<string> result = [];
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
                {
                    result.Add(value);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } single)
        {
            result.Add(single);
        }

        return result;
    }

    private static List<string> BuildFallbackList(IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return [];
        }

        List<string> result = [];
        foreach (string value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? NullIfEmpty(string? value)
    {
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>Formats a date in the canonical IMAP envelope form.</summary>
    /// <param name="value">The date.</param>
    /// <returns>The formatted date.</returns>
    public static string FormatDate(DateTimeOffset value)
    {
        int totalMinutes = (int)value.Offset.TotalMinutes;
        char sign = totalMinutes < 0 ? '-' : '+';
        int absolute = Math.Abs(totalMinutes);
        return value.ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture)
            + sign
            + (absolute / 60).ToString("00", CultureInfo.InvariantCulture)
            + (absolute % 60).ToString("00", CultureInfo.InvariantCulture);
    }
}
