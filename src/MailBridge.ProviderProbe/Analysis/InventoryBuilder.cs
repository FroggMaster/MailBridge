using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailBridge.ProviderProbe.Model;
using MailBridge.ProviderProbe.Security;

namespace MailBridge.ProviderProbe.Analysis;

/// <summary>
/// Builds an <see cref="EndpointInventoryDocument"/> from captured exchanges or from HAR derived
/// <see cref="InventorySample"/> records. The builder never emits header values, query parameter values or
/// request body values, only methods, path templates, names and status metadata.
/// </summary>
public static class InventoryBuilder
{
    private static readonly Regex _uuidPattern = new(
        @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Builds an inventory directly from emitted exchanges produced by a capture.
    /// </summary>
    /// <param name="provider">Provider label, for example <c>mail.com</c>.</param>
    /// <param name="source">Inventory source label, typically <c>capture</c>.</param>
    /// <param name="exchanges">Emitted exchanges in observation order.</param>
    /// <param name="generatedAtUtc">UTC timestamp for the document, or <see langword="null"/> to use now.</param>
    /// <returns>The endpoint inventory document.</returns>
    public static EndpointInventoryDocument FromEmitted(
        string provider,
        string source,
        IReadOnlyList<EmittedExchange> exchanges,
        DateTimeOffset? generatedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(exchanges);

        List<InventorySample> samples = [];
        foreach (EmittedExchange exchange in exchanges)
        {
            CapturedExchange raw = exchange.Source;
            CapturedRequest request = raw.Request;
            CapturedResponse? response = raw.Response;
            string? requestContentType = request.PostDataContentType ?? FindHeaderValue(request.Headers, "content-type");
            string? responseContentType = response is null
                ? null
                : response.ContentType ?? FindHeaderValue(response.Headers, "content-type");
            samples.Add(new InventorySample(
                request.Method,
                request.Url,
                exchange.RedactedUrl,
                request.Headers,
                requestContentType,
                request.PostData,
                responseContentType,
                response?.Status,
                response?.SizeBytes ?? 0,
                request.ResourceType,
                raw.Failure));
        }

        return Build(provider, source, samples, generatedAtUtc);
    }

    /// <summary>
    /// Builds an inventory from independent request samples.
    /// </summary>
    /// <param name="provider">Provider label.</param>
    /// <param name="source">Inventory source label.</param>
    /// <param name="samples">One sample per observed request.</param>
    /// <param name="generatedAtUtc">UTC timestamp for the document, or <see langword="null"/> to use now.</param>
    /// <returns>The endpoint inventory document.</returns>
    public static EndpointInventoryDocument Build(
        string provider,
        string source,
        IReadOnlyList<InventorySample> samples,
        DateTimeOffset? generatedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(samples);

        Dictionary<GroupKey, List<ParsedSample>> groups = [];
        foreach (InventorySample sample in samples)
        {
            ParsedSample parsed = ParseSample(sample);
            if (!groups.TryGetValue(parsed.Key, out List<ParsedSample>? list))
            {
                list = [];
                groups[parsed.Key] = list;
            }

            list.Add(parsed);
        }

        List<EndpointInventoryEntry> entries = [];
        foreach (KeyValuePair<GroupKey, List<ParsedSample>> group in groups)
        {
            entries.Add(BuildEntry(group.Key, group.Value));
        }

        entries.Sort(static (left, right) =>
        {
            int comparison = string.CompareOrdinal(left.Path, right.Path);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = string.CompareOrdinal(left.Method, right.Method);
            if (comparison != 0)
            {
                return comparison;
            }

            return string.CompareOrdinal(left.Host, right.Host);
        });

        return new EndpointInventoryDocument(
            1,
            provider,
            generatedAtUtc ?? DateTimeOffset.UtcNow,
            source,
            entries);
    }

    private static ParsedSample ParseSample(InventorySample sample)
    {
        string method = (sample.Method ?? string.Empty).Trim().ToUpperInvariant();
        if (method.Length == 0)
        {
            method = "GET";
        }

        string rawUrl = sample.RawUrl ?? string.Empty;
        string redactedUrl = string.IsNullOrEmpty(sample.RedactedUrl) ? rawUrl : sample.RedactedUrl;

        ExtractUrlParts(rawUrl, out string host, out string rawPath, out string query);
        ExtractPath(redactedUrl, out string redactedPath);

        List<PathParamSample> parameters = [];
        string templatePath = BuildTemplatePath(rawPath, redactedPath, parameters);
        SortedSet<string> queryNames = ExtractQueryNames(query);

        string? contentType = sample.RequestContentType ?? FindHeaderValue(sample.RequestHeaders, "content-type");
        IReadOnlyList<string> bodyKeys = ExtractBodyKeys(sample.RequestBody, contentType);
        string requestContentType = NormalizeContentType(contentType);
        string responseContentType = NormalizeContentType(sample.ResponseContentType);
        string auth = DetectAuthScheme(sample.RequestHeaders);

        return new ParsedSample(
            new GroupKey(method, host, templatePath),
            parameters,
            queryNames,
            bodyKeys,
            requestContentType,
            responseContentType,
            sample.Status,
            sample.ResponseSizeBytes < 0 ? 0 : sample.ResponseSizeBytes,
            string.IsNullOrWhiteSpace(sample.ResourceType) ? null : sample.ResourceType.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(sample.Failure) ? null : sample.Failure,
            auth);
    }

    private static EndpointInventoryEntry BuildEntry(GroupKey key, List<ParsedSample> samples)
    {
        SortedSet<string> requestTypes = new(StringComparer.Ordinal);
        SortedSet<string> responseTypes = new(StringComparer.Ordinal);
        SortedSet<int> statuses = [];
        SortedSet<string> queryNames = new(StringComparer.Ordinal);
        SortedSet<string> bodyKeys = new(StringComparer.Ordinal);
        SortedSet<string> resourceTypes = new(StringComparer.Ordinal);
        List<string> sampleParameters = [];
        HashSet<string> seenParameters = new(StringComparer.Ordinal);
        long maxResponseSize = 0;
        bool anyFailure = false;

        foreach (ParsedSample sample in samples)
        {
            if (sample.RequestContentType.Length > 0)
            {
                requestTypes.Add(sample.RequestContentType);
            }

            if (sample.ResponseContentType.Length > 0)
            {
                responseTypes.Add(sample.ResponseContentType);
            }

            if (sample.Status is int status)
            {
                statuses.Add(status);
            }

            foreach (string name in sample.QueryNames)
            {
                queryNames.Add(name);
            }

            foreach (string bodyKey in sample.BodyKeys)
            {
                bodyKeys.Add(bodyKey);
            }

            if (sample.ResourceType is not null)
            {
                resourceTypes.Add(sample.ResourceType);
            }

            if (sample.ResponseSizeBytes > maxResponseSize)
            {
                maxResponseSize = sample.ResponseSizeBytes;
            }

            if (sample.Failure is not null)
            {
                anyFailure = true;
            }

            foreach (PathParamSample parameter in sample.Parameters)
            {
                string text = parameter.Placeholder + "=" + parameter.Value;
                if (sampleParameters.Count < 8 && seenParameters.Add(text))
                {
                    sampleParameters.Add(text);
                }
            }
        }

        string auth = SelectAuth(samples);
        string purpose = InferPurpose(key.Method, key.Path, responseTypes);
        string notes = BuildNotes(queryNames, bodyKeys, resourceTypes, responseTypes, anyFailure);

        return new EndpointInventoryEntry(
            key.Method,
            key.Path,
            key.Host,
            purpose,
            auth,
            string.Join(", ", requestTypes),
            string.Join(", ", responseTypes),
            statuses.ToArray(),
            maxResponseSize,
            "observed",
            sampleParameters,
            notes);
    }

    private static void ExtractUrlParts(string url, out string host, out string path, out string query)
    {
        host = string.Empty;
        path = "/";
        query = string.Empty;
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            host = uri.IsDefaultPort
                ? uri.Host
                : uri.Host + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
            path = uri.AbsolutePath;
            query = uri.Query.TrimStart('?');
        }
        else
        {
            SplitRelativeUrl(url, out path, out query);
        }

        if (path.Length == 0)
        {
            path = "/";
        }

        int hashIndex = query.IndexOf('#');
        if (hashIndex >= 0)
        {
            query = query[..hashIndex];
        }
    }

    private static void ExtractPath(string url, out string path)
    {
        if (string.IsNullOrEmpty(url))
        {
            path = "/";
            return;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            path = uri.AbsolutePath;
        }
        else
        {
            SplitRelativeUrl(url, out path, out _);
        }

        if (string.IsNullOrEmpty(path))
        {
            path = "/";
        }
    }

    private static void SplitRelativeUrl(string url, out string path, out string query)
    {
        string working = url;
        int hashIndex = working.IndexOf('#');
        if (hashIndex >= 0)
        {
            working = working[..hashIndex];
        }

        int queryIndex = working.IndexOf('?');
        if (queryIndex >= 0)
        {
            query = working[(queryIndex + 1)..];
            working = working[..queryIndex];
        }
        else
        {
            query = string.Empty;
        }

        int schemeIndex = working.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            int pathStart = working.IndexOf('/', schemeIndex + 3);
            path = pathStart >= 0 ? working[pathStart..] : "/";
        }
        else
        {
            path = working;
        }

        if (path.Length == 0)
        {
            path = "/";
        }
    }

    private static string BuildTemplatePath(string rawPath, string redactedPath, List<PathParamSample> parameters)
    {
        string normalizedRaw = rawPath.StartsWith('/') ? rawPath : "/" + rawPath;
        string normalizedRedacted = redactedPath.StartsWith('/') ? redactedPath : "/" + redactedPath;
        string[] rawSegments = normalizedRaw.Split('/');
        string[] redactedSegments = normalizedRedacted.Split('/');
        bool aligned = rawSegments.Length == redactedSegments.Length;

        List<string> mapped = new(rawSegments.Length);
        HashSet<string> usedPlaceholders = new(StringComparer.Ordinal);
        string previousLiteral = string.Empty;

        for (int i = 0; i < rawSegments.Length; i++)
        {
            string rawSegment = rawSegments[i];
            if (i == 0)
            {
                mapped.Add(string.Empty);
                continue;
            }

            if (rawSegment.Length == 0)
            {
                mapped.Add(string.Empty);
                continue;
            }

            string redactedSegment = aligned ? redactedSegments[i] : rawSegment;
            string decoded = DecodeComponent(rawSegment).Trim();
            bool masked = redactedSegment.StartsWith("[REDACTED:", StringComparison.Ordinal);

            if (masked || SecretDetector.IsJwtLike(decoded) || SecretDetector.IsLongBlob(decoded))
            {
                string placeholder = MakeUnique("token", usedPlaceholders);
                mapped.Add("{" + placeholder + "}");
                parameters.Add(new PathParamSample(placeholder, "[redacted]"));
                previousLiteral = string.Empty;
                continue;
            }

            string? placeholderBase = ClassifyIdPlaceholder(decoded, previousLiteral);
            if (placeholderBase is not null)
            {
                string placeholder = MakeUnique(placeholderBase, usedPlaceholders);
                mapped.Add("{" + placeholder + "}");
                parameters.Add(new PathParamSample(placeholder, rawSegment));
                previousLiteral = string.Empty;
                continue;
            }

            mapped.Add(rawSegment);
            previousLiteral = decoded.ToLowerInvariant();
        }

        string template = string.Join('/', mapped);
        return template.Length == 0 ? "/" : template;
    }

    private static string? ClassifyIdPlaceholder(string segment, string previousLiteral)
    {
        if (segment.Length == 0)
        {
            return null;
        }

        bool numeric = segment.Length <= 18 && AllDigits(segment);
        bool uuid = _uuidPattern.IsMatch(segment);
        bool hex = segment.Length is >= 8 and <= 39 && AllHex(segment);
        if (!numeric && !uuid && !hex)
        {
            return null;
        }

        return previousLiteral switch
        {
            "message" or "messages" or "mail" or "mails" or "mailitem" or "mailitems" or "email" or "emails" or "msg" or "msgs" => "messageId",
            "attachment" or "attachments" or "attach" => "attachmentId",
            "folder" or "folders" or "mailbox" or "mailboxes" or "label" or "labels" => "folderId",
            "user" or "users" or "profile" => "userId",
            "account" or "accounts" => "accountId",
            "thread" or "threads" or "conversation" or "conversations" => "threadId",
            "draft" or "drafts" => "draftId",
            _ => "id",
        };
    }

    private static string MakeUnique(string baseName, HashSet<string> used)
    {
        if (used.Add(baseName))
        {
            return baseName;
        }

        int suffix = 2;
        while (!used.Add(baseName + suffix.ToString(CultureInfo.InvariantCulture)))
        {
            suffix++;
        }

        return baseName + suffix.ToString(CultureInfo.InvariantCulture);
    }

    private static SortedSet<string> ExtractQueryNames(string query)
    {
        SortedSet<string> names = new(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
        {
            return names;
        }

        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equalsIndex = part.IndexOf('=');
            string rawName = equalsIndex >= 0 ? part[..equalsIndex] : part;
            string name = DecodeComponent(rawName.Replace('+', ' ')).Trim();
            if (name.Length > 0)
            {
                names.Add(name.Length > 60 ? name[..60] : name);
            }
        }

        return names;
    }

    private static IReadOnlyList<string> ExtractBodyKeys(string? body, string? contentType)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        string mediaType = Redactor.ExtractMediaType(contentType);
        SortedSet<string> keys = new(StringComparer.Ordinal);
        if (mediaType.Contains("json", StringComparison.Ordinal))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(
                    body,
                    new JsonDocumentOptions
                    {
                        AllowTrailingCommas = true,
                        CommentHandling = JsonCommentHandling.Skip,
                    });
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty property in document.RootElement.EnumerateObject())
                    {
                        keys.Add(property.Name);
                    }
                }
            }
            catch (JsonException)
            {
                return [];
            }
        }
        else if (mediaType == "application/x-www-form-urlencoded")
        {
            foreach (string part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equalsIndex = part.IndexOf('=');
                string rawName = equalsIndex >= 0 ? part[..equalsIndex] : part;
                string name = DecodeComponent(rawName.Replace('+', ' ')).Trim();
                if (name.Length > 0)
                {
                    keys.Add(name);
                }
            }
        }

        return keys.ToArray();
    }

    private static string DetectAuthScheme(IReadOnlyList<HeaderPair>? headers)
    {
        if (headers is null)
        {
            return "unknown";
        }

        string? authorization = null;
        bool hasCookie = false;
        string? otherAuthHeader = null;

        foreach (HeaderPair header in headers)
        {
            string lower = header.Name.ToLowerInvariant();
            bool hasValue = !string.IsNullOrWhiteSpace(header.Value);
            if (lower == "authorization")
            {
                if (hasValue)
                {
                    authorization = header.Value;
                }
            }
            else if (lower == "cookie")
            {
                if (hasValue)
                {
                    hasCookie = true;
                }
            }
            else if (lower is "x-api-key" or "api-key" or "apikey" or "x-auth-token" or "x-access-token" or "x-session-token")
            {
                if (hasValue && otherAuthHeader is null)
                {
                    otherAuthHeader = lower;
                }
            }
        }

        if (authorization is not null)
        {
            string trimmed = authorization.TrimStart();
            return trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? "bearer"
                : "header:authorization";
        }

        if (hasCookie)
        {
            return "cookie";
        }

        if (otherAuthHeader is not null)
        {
            return "header:" + otherAuthHeader;
        }

        return "none";
    }

    private static string SelectAuth(List<ParsedSample> samples)
    {
        bool anyBearer = false;
        string? headerAuth = null;
        bool anyCookie = false;
        bool anyNone = false;

        foreach (ParsedSample sample in samples)
        {
            if (sample.Auth == "bearer")
            {
                anyBearer = true;
            }
            else if (sample.Auth == "cookie")
            {
                anyCookie = true;
            }
            else if (sample.Auth == "none")
            {
                anyNone = true;
            }
            else if (sample.Auth.StartsWith("header:", StringComparison.Ordinal) && headerAuth is null)
            {
                headerAuth = sample.Auth;
            }
        }

        if (anyBearer)
        {
            return "bearer";
        }

        if (headerAuth is not null)
        {
            return headerAuth;
        }

        if (anyCookie)
        {
            return "cookie";
        }

        if (anyNone)
        {
            return "none";
        }

        return "unknown";
    }

    private static string InferPurpose(string method, string templatePath, SortedSet<string> responseTypes)
    {
        string lower = templatePath.ToLowerInvariant();
        bool isWrite = method is "POST" or "PUT" or "PATCH";
        bool isGet = method == "GET";
        bool hasHtml = responseTypes.Contains("text/html");
        bool hasJson = responseTypes.Any(static type => type.Contains("json", StringComparison.Ordinal));
        bool rawResponse = responseTypes.Contains("message/rfc822")
            || lower.EndsWith(".eml", StringComparison.Ordinal)
            || ContainsAny(lower, "/raw", "original");

        if (ContainsAny(lower, "challenge", "mfa", "2fa", "captcha", "otp", "totp"))
        {
            return isWrite ? "verify authentication challenge" : "fetch authentication challenge";
        }

        if (ContainsAny(lower, "login", "signin", "sign-in", "sign_in", "authenticate", "session", "logout", "signout", "sign-out"))
        {
            if (isWrite)
            {
                return "authenticate session";
            }

            if (ContainsAny(lower, "logout", "signout", "sign-out"))
            {
                return "end session";
            }

            return hasHtml ? "login page" : "session or auth check";
        }

        if (rawResponse || ContainsAny(lower, "/raw"))
        {
            return "fetch raw message";
        }

        if (ContainsAny(lower, "attachment", "attach"))
        {
            return isWrite ? "upload or modify attachment" : "fetch attachment";
        }

        if (ContainsAny(lower, "folder", "mailbox", "label"))
        {
            return isWrite ? "modify folders" : "list folders";
        }

        if (ContainsAny(lower, "send", "compose", "outbound", "smtp"))
        {
            return isWrite ? "send message" : "open compose";
        }

        if (ContainsAny(lower, "draft"))
        {
            return isWrite ? "modify drafts" : "list drafts";
        }

        if (ContainsAny(lower, "settings", "preferences", "config"))
        {
            return isWrite ? "update settings" : "get settings";
        }

        if (ContainsAny(lower, "search"))
        {
            return "search messages";
        }

        if (ContainsAny(lower, "message", "messages", "mail", "mails", "inbox", "thread", "threads"))
        {
            if (isWrite)
            {
                return "modify messages";
            }

            if (templatePath.Contains('{', StringComparison.Ordinal))
            {
                return "get message details";
            }

            return "list messages";
        }

        if (isGet && hasHtml)
        {
            return "page navigation";
        }

        if (isGet && hasJson)
        {
            return "data query";
        }

        if (isGet)
        {
            return "resource fetch";
        }

        if (method == "DELETE")
        {
            return "delete resource";
        }

        return isWrite ? "submit data" : "network request";
    }

    private static string BuildNotes(
        SortedSet<string> queryNames,
        SortedSet<string> bodyKeys,
        SortedSet<string> resourceTypes,
        SortedSet<string> responseTypes,
        bool anyFailure)
    {
        List<string> parts = [];
        if (queryNames.Count > 0)
        {
            parts.Add("query: " + string.Join(", ", queryNames));
        }

        if (bodyKeys.Count > 0)
        {
            parts.Add("request body keys: " + string.Join(", ", bodyKeys));
        }

        if (resourceTypes.Count > 0)
        {
            parts.Add("resource types: " + string.Join(", ", resourceTypes));
        }

        if (responseTypes.Contains("message/rfc822"))
        {
            parts.Add("raw MIME response");
        }

        if (responseTypes.Contains("application/octet-stream"))
        {
            parts.Add("binary attachment response");
        }

        if (anyFailure)
        {
            parts.Add("network failure or abort observed");
        }

        return string.Join("; ", parts);
    }

    private static string NormalizeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return string.Empty;
        }

        string mediaType = Redactor.ExtractMediaType(contentType);
        if (mediaType.Length == 0)
        {
            return string.Empty;
        }

        return mediaType.Length > 120 ? mediaType[..120] : mediaType;
    }

    private static string? FindHeaderValue(IReadOnlyList<HeaderPair>? headers, string name)
    {
        if (headers is null)
        {
            return null;
        }

        foreach (HeaderPair header in headers)
        {
            if (string.Equals(header.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return header.Value;
            }
        }

        return null;
    }

    private static bool ContainsAny(string text, params string[] fragments)
    {
        foreach (string fragment in fragments)
        {
            if (text.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AllDigits(string value)
    {
        foreach (char c in value)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static bool AllHex(string value)
    {
        foreach (char c in value)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex)
            {
                return false;
            }
        }

        return value.Length > 0;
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

    private readonly record struct GroupKey(string Method, string Host, string Path);

    private sealed record PathParamSample(string Placeholder, string Value);

    private sealed record ParsedSample(
        GroupKey Key,
        IReadOnlyList<PathParamSample> Parameters,
        SortedSet<string> QueryNames,
        IReadOnlyList<string> BodyKeys,
        string RequestContentType,
        string ResponseContentType,
        int? Status,
        long ResponseSizeBytes,
        string? ResourceType,
        string? Failure,
        string Auth);
}
