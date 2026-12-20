namespace MailBridge.Browser;

/// <summary>
/// A request the application made while the browser session was open. Sensitive headers are omitted
/// at capture time and the body is held in memory only so that the provider can observe the request
/// shape the application itself uses.
/// </summary>
/// <param name="Sequence">Zero based order of observation within the session.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Url">The absolute request URL.</param>
/// <param name="Headers">The request headers, with authorization, cookie and host headers removed.</param>
/// <param name="ContentType">The request content type, when present.</param>
/// <param name="PostData">The request body as text when the browser exposed it.</param>
/// <param name="ObservedAtUtc">When the request was observed.</param>
public sealed record BrowserObservedRequest(
    long Sequence,
    string Method,
    string Url,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    string? ContentType,
    string? PostData,
    DateTimeOffset ObservedAtUtc)
{
    /// <summary>Reads the first header with the given name, or <see langword="null"/> when it is absent.</summary>
    /// <param name="name">The header name, matched case insensitively.</param>
    /// <returns>The header value, or <see langword="null"/>.</returns>
    public string? GetHeader(string name)
    {
        foreach (KeyValuePair<string, string> header in Headers)
        {
            if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return header.Value;
            }
        }

        return null;
    }

    /// <summary>Returns a description that contains only the sequence, method and URL, never headers or body.</summary>
    /// <returns>A non-sensitive description.</returns>
    public override string ToString()
    {
        return "#" + Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + Method + " " + Url;
    }
}

/// <summary>The outcome of clicking a label and waiting for a request that the click triggered.</summary>
/// <param name="Clicked">Whether a matching visible element was found and clicked.</param>
/// <param name="Request">The observed request, or <see langword="null"/> when none arrived in time.</param>
public sealed record BrowserClickResult(bool Clicked, BrowserObservedRequest? Request);
