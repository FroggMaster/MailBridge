using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MailBridge.ProviderProbe.Model;

namespace MailBridge.ProviderProbe.Security;

/// <summary>
/// Applies the probe redaction rules to headers, URLs, structured request and response bodies and MIME
/// messages, and records an event for every replacement. Original secret values are never stored in events.
/// </summary>
public sealed class Redactor
{
    private static readonly Regex _jwtPattern = new(
        @"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex _blobPattern = new(
        @"(?<![A-Za-z0-9+/=_-])[A-Za-z0-9+/=_-]{40,}(?![A-Za-z0-9+/=_-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions _jsonWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _sync = new();
    private readonly List<RedactionEvent> _events = [];

    /// <summary>
    /// Gets the redaction events recorded so far, in order of application.
    /// </summary>
    public IReadOnlyList<RedactionEvent> Events
    {
        get
        {
            lock (_sync)
            {
                return _events.ToArray();
            }
        }
    }

    /// <summary>
    /// Builds the replacement marker for a redaction kind.
    /// </summary>
    /// <param name="kind">Short lowercase kind such as <c>header</c> or <c>jwt</c>.</param>
    /// <returns>The marker in the form <c>[REDACTED:&lt;kind&gt;]</c>.</returns>
    public static string Marker(string kind) => $"[REDACTED:{kind}]";

    /// <summary>
    /// Builds a redaction report from the recorded events.
    /// </summary>
    /// <param name="generatedAtUtc">UTC timestamp to record in the report.</param>
    /// <returns>The redaction report document.</returns>
    public RedactionReportDocument BuildReport(DateTimeOffset generatedAtUtc)
    {
        IReadOnlyList<RedactionEvent> events = Events;
        SortedDictionary<string, int> byKind = new(StringComparer.Ordinal);
        foreach (RedactionEvent item in events)
        {
            byKind[item.Kind] = byKind.TryGetValue(item.Kind, out int count) ? count + 1 : 1;
        }

        return new RedactionReportDocument(
            1,
            generatedAtUtc,
            "[REDACTED:<kind>]",
            events.Count,
            byKind,
            events);
    }

    /// <summary>
    /// Redacts a single header value according to the header name and value shape.
    /// </summary>
    /// <param name="name">Header name.</param>
    /// <param name="value">Header value.</param>
    /// <param name="location">Artifact location used in the redaction report.</param>
    /// <returns>The redacted value.</returns>
    public string RedactHeaderValue(string name, string value, string location)
    {
        if (SecretDetector.IsSensitiveHeaderName(name))
        {
            string kind = SecretDetector.HeaderRedactionKind(name);
            Record(location, name, kind);
            if (kind == "authorization")
            {
                string scheme = ExtractAuthScheme(value);
                if (scheme.Length > 0)
                {
                    return scheme + " " + Marker(kind);
                }
            }

            return Marker(kind);
        }

        if (SecretDetector.IsUrlValuedHeader(name))
        {
            return RedactUrl(value.Trim(), location);
        }

        string trimmed = value.Trim();
        if (SecretDetector.IsJwtLike(trimmed))
        {
            Record(location, name, "jwt");
            return Marker("jwt");
        }

        if (SecretDetector.IsLongBlob(trimmed))
        {
            Record(location, name, "blob");
            return Marker("blob");
        }

        return value;
    }

    /// <summary>
    /// Redacts a list of headers, preserving order and names.
    /// </summary>
    /// <param name="headers">Headers to sanitize.</param>
    /// <param name="location">Artifact location used in the redaction report.</param>
    /// <returns>A new list containing the sanitized headers.</returns>
    public IReadOnlyList<HeaderPair> RedactHeaders(IEnumerable<HeaderPair> headers, string location)
    {
        List<HeaderPair> result = [];
        foreach (HeaderPair header in headers)
        {
            result.Add(new HeaderPair(header.Name, RedactHeaderValue(header.Name, header.Value, location)));
        }

        return result;
    }

    /// <summary>
    /// Redacts sensitive parts of a URL while preserving scheme, host, path structure, method-independent
    /// routing information and non-sensitive query parameters. Sensitive query parameter values, JWT or long
    /// blob path segments and embedded userinfo are replaced with markers.
    /// </summary>
    /// <param name="url">URL or relative URL.</param>
    /// <param name="location">Artifact location used in the redaction report.</param>
    /// <returns>The redacted URL.</returns>
    public string RedactUrl(string url, string location)
    {
        if (string.IsNullOrEmpty(url))
        {
            return url;
        }

        string fragment = string.Empty;
        int hashIndex = url.IndexOf('#');
        if (hashIndex >= 0)
        {
            fragment = url[(hashIndex + 1)..];
            url = url[..hashIndex];
        }

        string query = string.Empty;
        int queryIndex = url.IndexOf('?');
        if (queryIndex >= 0)
        {
            query = url[(queryIndex + 1)..];
            url = url[..queryIndex];
        }

        int schemeIndex = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            int authorityStart = schemeIndex + 3;
            int authorityEnd = url.IndexOf('/', authorityStart);
            if (authorityEnd < 0)
            {
                authorityEnd = url.Length;
            }

            string authority = url[authorityStart..authorityEnd];
            int atIndex = authority.LastIndexOf('@');
            if (atIndex >= 0)
            {
                Record(location, "url-userinfo", "credentials");
                url = string.Concat(url.AsSpan(0, authorityStart), Marker("credentials"), url.AsSpan(authorityStart + atIndex));
            }
        }

        int pathStart = -1;
        if (schemeIndex >= 0)
        {
            pathStart = url.IndexOf('/', schemeIndex + 3);
        }
        else if (url.StartsWith('/'))
        {
            pathStart = 0;
        }

        if (pathStart >= 0 && pathStart < url.Length)
        {
            string[] segments = url[pathStart..].Split('/');
            for (int i = 1; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (segment.Length == 0)
                {
                    continue;
                }

                string decoded = DecodeComponent(segment).Trim();
                if (SecretDetector.IsJwtLike(decoded))
                {
                    segments[i] = Marker("jwt");
                    Record(location, "url-path", "jwt");
                }
                else if (SecretDetector.IsLongBlob(decoded))
                {
                    segments[i] = Marker("blob");
                    Record(location, "url-path", "blob");
                }
            }

            url = string.Concat(url.AsSpan(0, pathStart), string.Join('/', segments));
        }

        if (query.Length > 0)
        {
            url = url + "?" + RedactPairs(query, location, true);
        }

        if (fragment.Length > 0)
        {
            url = url + "#" + RedactFragment(fragment, location);
        }

        return url;
    }

    /// <summary>
    /// Redacts a JSON document: sensitive property names anywhere in the tree have their values replaced
    /// with a marker, and string values that are JWTs or long blobs are replaced as well. Non-sensitive keys
    /// and values (subjects, folder names, message ids) are preserved. Malformed JSON falls back to text
    /// scanning for JWT and blob shaped secrets.
    /// </summary>
    /// <param name="json">JSON text.</param>
    /// <param name="location">Artifact location used in the redaction report.</param>
    /// <returns>The redacted JSON text, or the text-scanned input when it could not be parsed.</returns>
    public string RedactJson(string json, string location)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(
                json,
                nodeOptions: null,
                documentOptions: new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });
        }
        catch (JsonException)
        {
            return RedactText(json, location);
        }

        if (root is null)
        {
            return json;
        }

        JsonNode? redacted = RedactNode(root, location, "$");
        return redacted is null ? json : redacted.ToJsonString(_jsonWriteOptions);
    }

    /// <summary>
    /// Redacts an <c>application/x-www-form-urlencoded</c> body. Sensitive form field names
    /// (<c>password</c>, <c>pwd</c>, <c>pin</c>, <c>code</c>, <c>otp</c>), sensitive key names
    /// (<c>token</c>, <c>secret</c> and similar) and JWT/blob shaped values are replaced.
    /// </summary>
    /// <param name="body">Form encoded body text.</param>
    /// <param name="location">Artifact location used in the redaction report.</param>
    /// <returns>The redacted form body.</returns>
    public string RedactFormBody(string body, string location)
    {
        if (string.IsNullOrEmpty(body))
        {
            return body;
        }

        string[] parts = body.Split('&');
        bool changed = false;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0)
            {
                continue;
            }

            int equalsIndex = part.IndexOf('=');
            string rawName = equalsIndex >= 0 ? part[..equalsIndex] : part;
            string rawValue = equalsIndex >= 0 ? part[(equalsIndex + 1)..] : string.Empty;
            string name = DecodeComponent(rawName.Replace('+', ' '));
            string value = DecodeComponent(rawValue.Replace('+', ' ')).Trim();

            string? kind = null;
            if (SecretDetector.IsSensitiveFormField(name))
            {
                kind = SecretDetector.FormFieldRedactionKind(name);
            }
            else if (SecretDetector.IsSensitiveJsonKey(name))
            {
                kind = SecretDetector.JsonKeyRedactionKind(name);
            }
            else if (SecretDetector.IsJwtLike(value))
            {
                kind = "jwt";
            }
            else if (SecretDetector.IsLongBlob(value))
            {
                kind = "blob";
            }

            if (kind is not null)
            {
                Record(location, name, kind);
                parts[i] = rawName + "=" + Marker(kind);
                changed = true;
            }
        }

        return changed ? string.Join('&', parts) : body;
    }

    /// <summary>
    /// Redacts free-form text such as HTML or script content by replacing embedded JWT shaped and long
    /// blob shaped substrings.
    /// </summary>
    /// <param name="text">Text to sanitize.</param>
    /// <param name="location">Artifact location used in the redaction report.</param>
    /// <returns>The redacted text.</returns>
    public string RedactText(string text, string location)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string result = _jwtPattern.Replace(text, match =>
        {
            _ = match;
            Record(location, "text", "jwt");
            return Marker("jwt");
        });

        result = _blobPattern.Replace(result, match =>
        {
            if (!SecretDetector.IsLongBlob(match.Value))
            {
                return match.Value;
            }

            Record(location, "text", "blob");
            return Marker("blob");
        });

        return result;
    }

    /// <summary>
    /// Redacts an HTTP request body according to its content type: JSON bodies get structural redaction,
    /// URL encoded forms get field redaction and anything else gets text scanning.
    /// </summary>
    /// <param name="body">Request body text, or <see langword="null"/>.</param>
    /// <param name="contentType">Request content type, or <see langword="null"/>.</param>
    /// <param name="location">Artifact location used in the redaction report.</param>
    /// <returns>The redacted body, or <see langword="null"/> when the input was <see langword="null"/>.</returns>
    public string? RedactPostData(string? body, string? contentType, string location)
    {
        if (body is null)
        {
            return null;
        }

        string mediaType = ExtractMediaType(contentType);
        if (mediaType.Contains("json", StringComparison.Ordinal))
        {
            return RedactJson(body, location);
        }

        if (mediaType == "application/x-www-form-urlencoded")
        {
            return RedactFormBody(body, location);
        }

        return RedactText(body, location);
    }

    /// <summary>
    /// Redacts a raw RFC 822 message by sanitizing sensitive header lines only. The header block is the text
    /// before the first blank line; the body after the blank line, including base64 parts and attachment
    /// data, is left byte-for-byte intact so captured MIME keeps its fidelity.
    /// </summary>
    /// <param name="message">Raw message text.</param>
    /// <param name="location">Artifact location used in the redaction report.</param>
    /// <returns>The message with sensitive header lines replaced, or the original text when nothing matched.</returns>
    public string RedactMime(string message, string location)
    {
        if (string.IsNullOrEmpty(message))
        {
            return message;
        }

        int separatorIndex = message.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string separator = "\r\n\r\n";
        int lineFeedIndex = message.IndexOf("\n\n", StringComparison.Ordinal);
        if (separatorIndex < 0 || (lineFeedIndex >= 0 && lineFeedIndex < separatorIndex))
        {
            separatorIndex = lineFeedIndex;
            separator = "\n\n";
        }

        if (separatorIndex < 0)
        {
            return message;
        }

        string newline = separator == "\r\n\r\n" ? "\r\n" : "\n";
        string headerBlock = message[..separatorIndex];
        string rest = message[separatorIndex..];
        string[] lines = headerBlock.Split(newline);
        List<string> output = [];
        bool changed = false;
        bool previousRedacted = false;

        foreach (string line in lines)
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                if (previousRedacted)
                {
                    changed = true;
                    continue;
                }

                output.Add(line);
                continue;
            }

            int colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                output.Add(line);
                previousRedacted = false;
                continue;
            }

            string name = line[..colonIndex].Trim();
            string value = line[(colonIndex + 1)..].Trim();
            string? kind = null;
            if (SecretDetector.IsSensitiveHeaderName(name))
            {
                kind = SecretDetector.HeaderRedactionKind(name);
            }
            else if (SecretDetector.IsJwtLike(value))
            {
                kind = "jwt";
            }
            else if (SecretDetector.IsLongBlob(value))
            {
                kind = "blob";
            }

            if (kind is not null)
            {
                Record(location, name, kind);
                output.Add($"{name}: {Marker(kind)}");
                previousRedacted = true;
                changed = true;
            }
            else
            {
                output.Add(line);
                previousRedacted = false;
            }
        }

        return changed ? string.Join(newline, output) + rest : message;
    }

    /// <summary>
    /// Gets the media type portion of a <c>Content-Type</c> value, lowercased and without parameters.
    /// </summary>
    /// <param name="contentType">Content type header value, or <see langword="null"/>.</param>
    /// <returns>The lowercased media type, or an empty string when none was supplied.</returns>
    public static string ExtractMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return string.Empty;
        }

        int semicolon = contentType.IndexOf(';');
        string mediaType = semicolon >= 0 ? contentType[..semicolon] : contentType;
        return mediaType.Trim().ToLowerInvariant();
    }

    private void Record(string location, string target, string kind)
    {
        string safeTarget = target.Length > 200 ? target[..200] : target;
        lock (_sync)
        {
            _events.Add(new RedactionEvent(location, safeTarget, kind, Marker(kind)));
        }
    }

    private string RedactPairs(string pairs, string location, bool treatAsQuery)
    {
        string[] parts = pairs.Split('&');
        bool changed = false;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0)
            {
                continue;
            }

            int equalsIndex = part.IndexOf('=');
            string rawName = equalsIndex >= 0 ? part[..equalsIndex] : part;
            string rawValue = equalsIndex >= 0 ? part[(equalsIndex + 1)..] : string.Empty;
            string name = DecodeComponent(rawName.Replace('+', ' '));
            string value = DecodeComponent(rawValue.Replace('+', ' ')).Trim();

            string? kind = null;
            if (SecretDetector.IsSensitiveJsonKey(name))
            {
                kind = SecretDetector.JsonKeyRedactionKind(name);
            }
            else if (treatAsQuery && SecretDetector.IsSensitiveFormField(name))
            {
                kind = SecretDetector.FormFieldRedactionKind(name);
            }
            else if (SecretDetector.IsJwtLike(value))
            {
                kind = "jwt";
            }
            else if (SecretDetector.IsLongBlob(value))
            {
                kind = "blob";
            }

            if (kind is not null)
            {
                Record(location, name, kind);
                parts[i] = rawName + "=" + Marker(kind);
                changed = true;
            }
        }

        return changed ? string.Join('&', parts) : pairs;
    }

    private string RedactFragment(string fragment, string location)
    {
        if (fragment.Contains('=', StringComparison.Ordinal))
        {
            return RedactPairs(fragment, location, true);
        }

        string decoded = DecodeComponent(fragment).Trim();
        if (SecretDetector.IsJwtLike(decoded))
        {
            Record(location, "url-fragment", "jwt");
            return Marker("jwt");
        }

        if (SecretDetector.IsLongBlob(decoded))
        {
            Record(location, "url-fragment", "blob");
            return Marker("blob");
        }

        return fragment;
    }

    private JsonNode? RedactNode(JsonNode? node, string location, string path)
    {
        switch (node)
        {
            case JsonObject jsonObject:
            {
                List<string> keys = [];
                foreach (KeyValuePair<string, JsonNode?> property in jsonObject)
                {
                    keys.Add(property.Key);
                }

                foreach (string key in keys)
                {
                    if (SecretDetector.IsSensitiveJsonKey(key))
                    {
                        string kind = SecretDetector.JsonKeyRedactionKind(key);
                        Record(location, key, kind);
                        jsonObject[key] = JsonValue.Create(Marker(kind));
                    }
                    else
                    {
                        JsonNode? child = jsonObject[key];
                        JsonNode? replacement = RedactNode(child, location, path + "." + key);
                        if (!ReferenceEquals(child, replacement))
                        {
                            jsonObject[key] = replacement;
                        }
                    }
                }

                return jsonObject;
            }

            case JsonArray jsonArray:
            {
                for (int i = 0; i < jsonArray.Count; i++)
                {
                    JsonNode? child = jsonArray[i];
                    JsonNode? replacement = RedactNode(child, location, $"{path}[{i}]");
                    if (!ReferenceEquals(child, replacement))
                    {
                        jsonArray[i] = replacement;
                    }
                }

                return jsonArray;
            }

            case JsonValue jsonValue:
            {
                if (jsonValue.TryGetValue(out string? text))
                {
                    string trimmed = text.Trim();
                    if (SecretDetector.IsJwtLike(trimmed))
                    {
                        Record(location, path, "jwt");
                        return JsonValue.Create(Marker("jwt"));
                    }

                    if (SecretDetector.IsLongBlob(trimmed))
                    {
                        Record(location, path, "blob");
                        return JsonValue.Create(Marker("blob"));
                    }
                }

                return jsonValue;
            }

            default:
                return node;
        }
    }

    private static string ExtractAuthScheme(string value)
    {
        string trimmed = value.Trim();
        int space = trimmed.IndexOf(' ');
        if (space <= 0)
        {
            return string.Empty;
        }

        string candidate = trimmed[..space];
        if (candidate.Length > 20)
        {
            return string.Empty;
        }

        foreach (char c in candidate)
        {
            bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
            if (!letter && c != '-')
            {
                return string.Empty;
            }
        }

        return candidate;
    }

    private static string DecodeComponent(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
