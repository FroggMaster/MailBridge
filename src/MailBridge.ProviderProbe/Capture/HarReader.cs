using System.Text;
using System.Text.Json;
using MailBridge.ProviderProbe.Model;

namespace MailBridge.ProviderProbe.Capture;

/// <summary>
/// Reads a HAR 1.2 document and converts its entries into <see cref="InventorySample"/> records so
/// <c>probe inspect</c> can rebuild the endpoint inventory without touching a browser.
/// </summary>
internal static class HarReader
{
    public static IReadOnlyList<InventorySample> ReadSamples(string harPath)
    {
        string json = File.ReadAllText(harPath);
        using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("log", out JsonElement log)
            || log.ValueKind != JsonValueKind.Object
            || !log.TryGetProperty("entries", out JsonElement entries)
            || entries.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The file is not a HAR document with log.entries.");
        }

        List<InventorySample> samples = [];
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            InventorySample? sample = ReadEntry(entry);
            if (sample is not null)
            {
                samples.Add(sample);
            }
        }

        return samples;
    }

    private static InventorySample? ReadEntry(JsonElement entry)
    {
        if (!entry.TryGetProperty("request", out JsonElement request) || request.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string method = GetString(request, "method") ?? "GET";
        string url = GetString(request, "url") ?? string.Empty;
        IReadOnlyList<HeaderPair>? requestHeaders = ReadHeaders(request);

        string? postMime = null;
        string? requestBody = null;
        if (request.TryGetProperty("postData", out JsonElement postData) && postData.ValueKind == JsonValueKind.Object)
        {
            postMime = GetString(postData, "mimeType");
            requestBody = GetString(postData, "text");
        }

        string? requestContentType = postMime ?? FindHeaderValue(requestHeaders, "content-type");

        int? status = null;
        long responseSize = 0;
        string? responseContentType = null;
        if (entry.TryGetProperty("response", out JsonElement response) && response.ValueKind == JsonValueKind.Object)
        {
            if (response.TryGetProperty("status", out JsonElement statusElement)
                && statusElement.ValueKind == JsonValueKind.Number
                && statusElement.TryGetInt32(out int statusValue)
                && statusValue > 0)
            {
                status = statusValue;
            }

            if (response.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Object)
            {
                responseContentType = GetString(content, "mimeType");
                if (content.TryGetProperty("size", out JsonElement sizeElement) && sizeElement.ValueKind == JsonValueKind.Number && sizeElement.TryGetInt64(out long sizeValue))
                {
                    responseSize = sizeValue;
                }
                else if (content.TryGetProperty("text", out JsonElement textElement) && textElement.ValueKind == JsonValueKind.String)
                {
                    responseSize = Encoding.UTF8.GetByteCount(textElement.GetString() ?? string.Empty);
                }
            }

            if (string.IsNullOrEmpty(responseContentType))
            {
                responseContentType = FindHeaderValue(ReadHeaders(response), "content-type");
            }
        }

        string? resourceType = GetString(entry, "_resourceType");
        string? failure = GetString(entry, "_failure") ?? GetString(entry, "_error");
        // Captured HAR files are already sanitized, so the URL is its own redacted form.
        return new InventorySample(
            method,
            url,
            url,
            requestHeaders,
            requestContentType,
            requestBody,
            responseContentType,
            status,
            responseSize,
            resourceType,
            failure);
    }

    private static IReadOnlyList<HeaderPair>? ReadHeaders(JsonElement owner)
    {
        if (!owner.TryGetProperty("headers", out JsonElement headers) || headers.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<HeaderPair> pairs = [];
        foreach (JsonElement header in headers.EnumerateArray())
        {
            if (header.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string name = GetString(header, "name") ?? string.Empty;
            string value = GetString(header, "value") ?? string.Empty;
            pairs.Add(new HeaderPair(name, value));
        }

        return pairs;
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

    private static string? GetString(JsonElement owner, string propertyName)
    {
        if (owner.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }
}
