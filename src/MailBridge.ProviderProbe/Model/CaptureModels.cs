namespace MailBridge.ProviderProbe.Model;

/// <summary>
/// A browser network request captured by <c>NetworkRecorder</c>. Values are raw (unredacted) until
/// the artifact pipeline sanitizes them.
/// </summary>
/// <param name="Method">HTTP method, for example <c>GET</c> or <c>POST</c>.</param>
/// <param name="Url">Full request URL.</param>
/// <param name="ResourceType">Playwright resource type, for example <c>document</c>, <c>fetch</c> or <c>xhr</c>.</param>
/// <param name="IsNavigationRequest">Whether the request was a top level or frame navigation.</param>
/// <param name="Headers">Request headers in the order reported by the browser.</param>
/// <param name="PostData">Request body decoded as text when the browser exposed it.</param>
/// <param name="PostDataContentType">Content type of the request body when the browser reported one.</param>
public sealed record CapturedRequest(
    string Method,
    string Url,
    string ResourceType,
    bool IsNavigationRequest,
    IReadOnlyList<HeaderPair> Headers,
    string? PostData,
    string? PostDataContentType);

/// <summary>
/// A browser network response captured by <c>NetworkRecorder</c>.
/// </summary>
/// <param name="Status">HTTP status code.</param>
/// <param name="StatusText">HTTP status text.</param>
/// <param name="ContentType">Raw <c>Content-Type</c> header value, if present.</param>
/// <param name="Headers">Response headers in the order reported by the browser.</param>
/// <param name="SizeBytes">Response body size in bytes, from the captured body or <c>Content-Length</c>.</param>
/// <param name="BodyBytes">Raw response body bytes when captured and within the configured limits; otherwise <see langword="null"/>.</param>
/// <param name="BodySkipReason">Why the body was not captured, or <see langword="null"/> when it was captured.</param>
public sealed record CapturedResponse(
    int Status,
    string StatusText,
    string? ContentType,
    IReadOnlyList<HeaderPair> Headers,
    long SizeBytes,
    byte[]? BodyBytes,
    string? BodySkipReason);

/// <summary>
/// One request and its optional response, ordered by when the request was observed.
/// </summary>
/// <param name="Sequence">Zero based order of observation.</param>
/// <param name="StartedAtUtc">UTC timestamp when the request event was received.</param>
/// <param name="DurationMs">Elapsed milliseconds from request start to response or failure.</param>
/// <param name="Request">The captured request.</param>
/// <param name="Response">The captured response, or <see langword="null"/> when no response was observed.</param>
/// <param name="Failure">Playwright failure text for requests that failed at the network level.</param>
public sealed record CapturedExchange(
    int Sequence,
    DateTimeOffset StartedAtUtc,
    double DurationMs,
    CapturedRequest Request,
    CapturedResponse? Response,
    string? Failure);

/// <summary>
/// A browser cookie captured at the end of a probe session, including its secret value.
/// </summary>
/// <param name="Name">Cookie name.</param>
/// <param name="Value">Cookie value. Sensitive: written only to <c>secrets/cookies.json</c>.</param>
/// <param name="Domain">Cookie domain.</param>
/// <param name="Path">Cookie path.</param>
/// <param name="ExpiresUtc">Expiry timestamp, or <see langword="null"/> for a session cookie.</param>
/// <param name="HttpOnly">Whether the cookie is HTTP only.</param>
/// <param name="Secure">Whether the cookie is limited to secure contexts.</param>
/// <param name="SameSite">SameSite attribute as reported by the browser.</param>
public sealed record CapturedCookie(
    string Name,
    string Value,
    string Domain,
    string Path,
    DateTimeOffset? ExpiresUtc,
    bool HttpOnly,
    bool Secure,
    string SameSite);
