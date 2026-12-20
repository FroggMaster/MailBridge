using System.Globalization;
using System.Text.Json;
using MailBridge.Core.Domain;

namespace MailBridge.Protocols.Imap;

/// <summary>
/// Formats the precomputed IMAP BODYSTRUCTURE stored on a message row. The stored JSON shape is recursive:
/// <code>
/// {
///   "type": "TEXT" | "MULTIPART" | "MESSAGE" | "APPLICATION" | ...,
///   "subtype": "PLAIN" | "MIXED" | "RFC822" | ...,
///   "params": { "charset": "utf-8" },          // or null
///   "id": "&lt;content-id&gt;",                      // or null
///   "description": "description",               // or null
///   "encoding": "7BIT" | "BASE64" | ...,
///   "size": 1234,
///   "lines": 12,                                // for TEXT and MESSAGE
///   "md5": "base64-md5",                        // or null
///   "disposition": { "type": "attachment", "params": { "filename": "a.txt" } },
///   "language": "en" | [ "en", "fr" ],
///   "location": "https://example.test/part",
///   "parts": [ { ... }, { ... } ],              // multipart children, recursive
///   "envelope": { ... },                        // message/rfc822, same shape as Envelope
///   "body": { ... }                             // message/rfc822, recursive body structure
/// }
/// </code>
/// A single part carries <c>type</c>, <c>subtype</c>, <c>encoding</c>, <c>size</c>, <c>lines</c> for text and
/// <c>envelope</c>, <c>body</c>, <c>lines</c> for <c>MESSAGE/RFC822</c>. A multipart carries <c>parts</c>.
/// The <c>md5</c>, <c>disposition</c>, <c>language</c> and <c>location</c> fields are emitted only for
/// BODYSTRUCTURE, not for the non-extended BODY form. Malformed or empty JSON falls back to a minimal
/// <c>TEXT/PLAIN</c> structure from the message size, never by parsing the payload.
/// </summary>
internal static class ImapBodyStructureFormatter
{
    /// <summary>Writes the body structure for a stored message.</summary>
    /// <param name="output">The response writer.</param>
    /// <param name="message">The message metadata.</param>
    /// <param name="extended">Whether to include the BODYSTRUCTURE extension fields.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the body structure has been written.</returns>
    public static async Task WriteAsync(
        ImapOutput output,
        Message message,
        bool extended,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(message.BodyStructure))
        {
            string stored = message.BodyStructure.Trim();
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
                    await WritePartAsync(output, document.RootElement, extended, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            catch (JsonException)
            {
            }
        }

        await WriteFallbackAsync(output, message.SizeBytes, extended, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WritePartAsync(
        ImapOutput output,
        JsonElement part,
        bool extended,
        CancellationToken cancellationToken)
    {
        string type = (GetString(part, "type") ?? "TEXT").ToUpperInvariant();
        bool isMultipart = string.Equals(type, "MULTIPART", StringComparison.Ordinal)
            || (TryGetProperty(part, "parts", out JsonElement partsProbe) && partsProbe.ValueKind == JsonValueKind.Array);
        if (isMultipart)
        {
            await WriteMultipartAsync(output, part, extended, cancellationToken).ConfigureAwait(false);
            return;
        }

        string subtype = (GetString(part, "subtype") ?? "PLAIN").ToUpperInvariant();
        string encoding = (GetString(part, "encoding") ?? "7BIT").ToUpperInvariant();
        await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(type, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(subtype, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteParamsAsync(output, part, "params", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(GetString(part, "id"), cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(GetString(part, "description"), cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(encoding, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(GetNumber(part, "size", 0).ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);

        if (type == "MESSAGE")
        {
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            if (TryGetProperty(part, "envelope", out JsonElement envelope)
                && envelope.ValueKind == JsonValueKind.Object)
            {
                await ImapEnvelopeFormatter.WriteElementAsync(output, envelope, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            }

            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            if (TryGetProperty(part, "body", out JsonElement body) && body.ValueKind == JsonValueKind.Object)
            {
                await WritePartAsync(output, body, extended, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await WriteFallbackAsync(output, 0, extended, cancellationToken).ConfigureAwait(false);
            }

            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(GetNumber(part, "lines", 0).ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }
        else if (type == "TEXT")
        {
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(GetNumber(part, "lines", 0).ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }

        if (extended)
        {
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await output.WriteNStringAsync(GetString(part, "md5"), cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await WriteDispositionAsync(output, part, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await WriteLanguageAsync(output, part, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await output.WriteNStringAsync(GetString(part, "location"), cancellationToken).ConfigureAwait(false);
        }

        await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteMultipartAsync(
        ImapOutput output,
        JsonElement part,
        bool extended,
        CancellationToken cancellationToken)
    {
        await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
        if (TryGetProperty(part, "parts", out JsonElement parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in parts.EnumerateArray())
            {
                if (child.ValueKind == JsonValueKind.Object)
                {
                    await WritePartAsync(output, child, extended, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        string subtype = (GetString(part, "subtype") ?? "MIXED").ToUpperInvariant();
        await output.WriteNStringAsync(subtype, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteParamsAsync(output, part, "params", cancellationToken).ConfigureAwait(false);
        if (extended)
        {
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await WriteDispositionAsync(output, part, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await WriteLanguageAsync(output, part, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            await output.WriteNStringAsync(GetString(part, "location"), cancellationToken).ConfigureAwait(false);
        }

        await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteFallbackAsync(
        ImapOutput output,
        long size,
        bool extended,
        CancellationToken cancellationToken)
    {
        long safeSize = size < 0 ? 0 : size;
        await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync("TEXT", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync("PLAIN", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" (", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync("CHARSET", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync("UTF-8", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(") NIL NIL ", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync("7BIT", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(safeSize.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" 1", cancellationToken).ConfigureAwait(false);
        if (extended)
        {
            await output.WriteAsync(" NIL NIL NIL NIL", cancellationToken).ConfigureAwait(false);
        }

        await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteParamsAsync(
        ImapOutput output,
        JsonElement part,
        string propertyName,
        CancellationToken cancellationToken)
    {
        if (!TryGetProperty(part, propertyName, out JsonElement parameters)
            || parameters.ValueKind != JsonValueKind.Object)
        {
            await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        int count = 0;
        foreach (JsonProperty _ in parameters.EnumerateObject())
        {
            count++;
        }

        if (count == 0)
        {
            await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
        bool first = true;
        foreach (JsonProperty parameter in parameters.EnumerateObject())
        {
            if (!first)
            {
                await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            }

            first = false;
            await output.WriteNStringAsync(parameter.Name.ToUpperInvariant(), cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            if (parameter.Value.ValueKind == JsonValueKind.String)
            {
                await output.WriteNStringAsync(parameter.Value.GetString(), cancellationToken).ConfigureAwait(false);
            }
            else if (parameter.Value.ValueKind == JsonValueKind.Number)
            {
                await output.WriteNStringAsync(parameter.Value.GetRawText(), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            }
        }

        await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteDispositionAsync(
        ImapOutput output,
        JsonElement part,
        CancellationToken cancellationToken)
    {
        if (!TryGetProperty(part, "disposition", out JsonElement disposition)
            || disposition.ValueKind != JsonValueKind.Object)
        {
            await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        string? type = GetString(disposition, "type");
        if (string.IsNullOrWhiteSpace(type))
        {
            await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
        await output.WriteNStringAsync(type.ToUpperInvariant(), cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
        await WriteParamsAsync(output, disposition, "params", cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteLanguageAsync(
        ImapOutput output,
        JsonElement part,
        CancellationToken cancellationToken)
    {
        if (!TryGetProperty(part, "language", out JsonElement language))
        {
            await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (language.ValueKind == JsonValueKind.String)
        {
            await output.WriteNStringAsync(language.GetString(), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (language.ValueKind != JsonValueKind.Array)
        {
            await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        List<string> values = [];
        foreach (JsonElement item in language.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
            {
                values.Add(value);
            }
        }

        if (values.Count == 0)
        {
            await output.WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (values.Count == 1)
        {
            await output.WriteNStringAsync(values[0], cancellationToken).ConfigureAwait(false);
            return;
        }

        await output.WriteAsync("(", cancellationToken).ConfigureAwait(false);
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            }

            await output.WriteNStringAsync(values[i], cancellationToken).ConfigureAwait(false);
        }

        await output.WriteAsync(")", cancellationToken).ConfigureAwait(false);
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

    private static string? GetString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long GetNumber(JsonElement element, string name, long fallback)
    {
        if (!TryGetProperty(element, name, out JsonElement value))
        {
            return fallback;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            return parsed;
        }

        return fallback;
    }
}
