using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MailBridge.ProviderProbe.Model;
using MailBridge.ProviderProbe.Security;

namespace MailBridge.ProviderProbe.Capture;

/// <summary>
/// Writes emitted, already redacted exchanges as a HAR 1.2 document. Custom annotations use the
/// underscore prefix reserved by HAR for vendor fields (<c>_sequence</c>, <c>_resourceType</c>,
/// <c>_artifact</c>, <c>_sha256</c> and similar).
/// </summary>
internal static class HarWriter
{
    public const string HarVersion = "1.2";
    public const string CreatorName = "MailBridge.ProviderProbe";
    public const string CreatorVersion = "0.1.0";

    public static async Task WriteAsync(string path, IReadOnlyList<EmittedExchange> exchanges, CancellationToken cancellationToken)
    {
        JsonArray entries = new();
        foreach (EmittedExchange emitted in exchanges)
        {
            entries.Add(BuildEntry(emitted));
        }

        JsonObject log = new()
        {
            ["version"] = HarVersion,
            ["creator"] = new JsonObject
            {
                ["name"] = CreatorName,
                ["version"] = CreatorVersion,
            },
            ["entries"] = entries,
        };
        JsonObject root = new() { ["log"] = log };
        string json = root.ToJsonString(ProbeJson.Options);
        await File.WriteAllTextAsync(path, json + Environment.NewLine, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject BuildEntry(EmittedExchange emitted)
    {
        CapturedExchange source = emitted.Source;
        CapturedRequest request = source.Request;
        CapturedResponse? response = source.Response;

        JsonObject requestObject = new()
        {
            ["method"] = request.Method,
            ["url"] = emitted.RedactedUrl,
            ["httpVersion"] = "HTTP/1.1",
            ["cookies"] = new JsonArray(),
            ["headers"] = ToHeadersArray(emitted.RedactedRequestHeaders),
            ["queryString"] = BuildQueryString(emitted.RedactedUrl),
            ["headersSize"] = -1,
            ["bodySize"] = emitted.RedactedPostData is null ? 0 : Encoding.UTF8.GetByteCount(emitted.RedactedPostData),
        };
        if (emitted.RedactedPostData is not null)
        {
            requestObject["postData"] = new JsonObject
            {
                ["mimeType"] = request.PostDataContentType ?? "application/octet-stream",
                ["text"] = emitted.RedactedPostData,
            };
        }

        JsonObject responseObject;
        if (response is null)
        {
            responseObject = new JsonObject
            {
                ["status"] = 0,
                ["statusText"] = string.Empty,
                ["httpVersion"] = "HTTP/1.1",
                ["cookies"] = new JsonArray(),
                ["headers"] = new JsonArray(),
                ["content"] = new JsonObject
                {
                    ["size"] = 0,
                    ["mimeType"] = string.Empty,
                },
                ["redirectURL"] = string.Empty,
                ["headersSize"] = -1,
                ["bodySize"] = 0,
                ["_error"] = source.Failure ?? "no response observed",
            };
        }
        else
        {
            JsonObject content = new()
            {
                ["size"] = response.SizeBytes,
                ["mimeType"] = Redactor.ExtractMediaType(response.ContentType),
            };
            if (emitted.RedactedResponseBodyText is not null)
            {
                content["text"] = emitted.RedactedResponseBodyText;
            }

            if (emitted.HarTextNote is not null)
            {
                content["_textNote"] = emitted.HarTextNote;
            }

            if (response.BodySkipReason is not null)
            {
                content["_skipReason"] = response.BodySkipReason;
            }

            if (emitted.StoredBody is StoredBody stored)
            {
                content["_artifact"] = stored.RelativePath;
                content["_sha256"] = stored.Sha256;
                content["_storedSizeBytes"] = stored.StoredSizeBytes;
                content["_verbatim"] = stored.Verbatim;
            }

            responseObject = new JsonObject
            {
                ["status"] = response.Status,
                ["statusText"] = response.StatusText,
                ["httpVersion"] = "HTTP/1.1",
                ["cookies"] = new JsonArray(),
                ["headers"] = ToHeadersArray(emitted.RedactedResponseHeaders ?? []),
                ["content"] = content,
                ["redirectURL"] = FindHeader(emitted.RedactedResponseHeaders, "location") ?? string.Empty,
                ["headersSize"] = -1,
                ["bodySize"] = response.SizeBytes,
            };
        }

        JsonObject entry = new()
        {
            ["startedDateTime"] = source.StartedAtUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["time"] = source.DurationMs,
            ["request"] = requestObject,
            ["response"] = responseObject,
            ["cache"] = new JsonObject(),
            ["timings"] = new JsonObject
            {
                ["send"] = 0,
                ["wait"] = source.DurationMs,
                ["receive"] = 0,
            },
            ["_sequence"] = source.Sequence,
            ["_resourceType"] = request.ResourceType,
            ["_isNavigationRequest"] = request.IsNavigationRequest,
        };
        if (source.Failure is not null)
        {
            entry["_failure"] = source.Failure;
        }

        return entry;
    }

    private static JsonArray ToHeadersArray(IReadOnlyList<HeaderPair> headers)
    {
        JsonArray array = new();
        foreach (HeaderPair header in headers)
        {
            array.Add(new JsonObject
            {
                ["name"] = header.Name,
                ["value"] = header.Value,
            });
        }

        return array;
    }

    private static JsonArray BuildQueryString(string redactedUrl)
    {
        JsonArray array = new();
        string working = redactedUrl;
        int hash = working.IndexOf('#');
        if (hash >= 0)
        {
            working = working[..hash];
        }

        int queryIndex = working.IndexOf('?');
        if (queryIndex < 0 || queryIndex == working.Length - 1)
        {
            return array;
        }

        string query = working[(queryIndex + 1)..];
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equalsIndex = part.IndexOf('=');
            string name = equalsIndex >= 0 ? part[..equalsIndex] : part;
            string value = equalsIndex >= 0 ? part[(equalsIndex + 1)..] : string.Empty;
            array.Add(new JsonObject
            {
                ["name"] = DecodeComponent(name),
                ["value"] = DecodeComponent(value),
            });
        }

        return array;
    }

    private static string? FindHeader(IReadOnlyList<HeaderPair>? headers, string name)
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

    private static string DecodeComponent(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
