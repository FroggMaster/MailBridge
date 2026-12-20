namespace MailBridge.ProviderProbe.Model;

/// <summary>
/// Classification of a captured response body, used to decide how it is redacted and stored.
/// </summary>
public enum BodyCategory
{
    /// <summary>
    /// No body was captured or the body was not eligible for storage.
    /// </summary>
    None,

    /// <summary>
    /// JSON or a JSON-like media type.
    /// </summary>
    Json,

    /// <summary>
    /// HTML text.
    /// </summary>
    Html,

    /// <summary>
    /// Other text such as plain text, CSS, JavaScript or XML.
    /// </summary>
    Text,

    /// <summary>
    /// Raw RFC 822 message content, from <c>message/rfc822</c>, a <c>.eml</c> filename or a header block.
    /// </summary>
    Mime,

    /// <summary>
    /// Binary attachment such as <c>application/octet-stream</c>.
    /// </summary>
    BinaryAttachment,
}

/// <summary>
/// A response body written to <c>captured-bodies/</c>.
/// </summary>
/// <param name="RelativePath">Path relative to the output directory, using forward slashes.</param>
/// <param name="Sha256">SHA-256 of the stored bytes as lowercase hexadecimal.</param>
/// <param name="StoredSizeBytes">Number of bytes written to disk.</param>
/// <param name="Verbatim">Whether the stored bytes are identical to the received bytes (binary attachments).</param>
/// <param name="Extension">File extension without the dot.</param>
/// <param name="Category">Body classification.</param>
public sealed record StoredBody(
    string RelativePath,
    string Sha256,
    long StoredSizeBytes,
    bool Verbatim,
    string Extension,
    BodyCategory Category);

/// <summary>
/// One captured exchange after redaction, artifact storage and HAR preparation.
/// </summary>
/// <param name="Source">The original raw exchange.</param>
/// <param name="RedactedUrl">Request URL with sensitive parts redacted.</param>
/// <param name="RedactedRequestHeaders">Request headers with sensitive values redacted.</param>
/// <param name="RedactedPostData">Request body text with sensitive values redacted, or <see langword="null"/>.</param>
/// <param name="RedactedResponseHeaders">Response headers with sensitive values redacted, or <see langword="null"/> when there is no response.</param>
/// <param name="RedactedResponseBodyText">Redacted response body text for the HAR when small enough to embed, or <see langword="null"/>.</param>
/// <param name="HarTextNote">Why the HAR omits response body text, or <see langword="null"/>.</param>
/// <param name="StoredBody">Stored body artifact information, or <see langword="null"/> when the body was not stored.</param>
public sealed record EmittedExchange(
    CapturedExchange Source,
    string RedactedUrl,
    IReadOnlyList<HeaderPair> RedactedRequestHeaders,
    string? RedactedPostData,
    IReadOnlyList<HeaderPair>? RedactedResponseHeaders,
    string? RedactedResponseBodyText,
    string? HarTextNote,
    StoredBody? StoredBody);

/// <summary>
/// Minimal request and response facts needed to build an endpoint inventory entry.
/// Produced either from a live capture or from reading a HAR file.
/// </summary>
/// <param name="Method">HTTP method.</param>
/// <param name="RawUrl">Original request URL.</param>
/// <param name="RedactedUrl">Request URL after redaction.</param>
/// <param name="RequestHeaders">Request headers, or <see langword="null"/> when unavailable.</param>
/// <param name="RequestContentType">Request body content type, or <see langword="null"/>.</param>
/// <param name="RequestBody">Raw request body text used only to list top-level key names in notes, or <see langword="null"/>.</param>
/// <param name="ResponseContentType">Response content type, or <see langword="null"/>.</param>
/// <param name="Status">Response status code, or <see langword="null"/> when no response was observed.</param>
/// <param name="ResponseSizeBytes">Response body size in bytes.</param>
/// <param name="ResourceType">Browser resource type such as <c>fetch</c> or <c>document</c>, or <see langword="null"/>.</param>
/// <param name="Failure">Network failure text, or <see langword="null"/>.</param>
public sealed record InventorySample(
    string Method,
    string RawUrl,
    string RedactedUrl,
    IReadOnlyList<HeaderPair>? RequestHeaders,
    string? RequestContentType,
    string? RequestBody,
    string? ResponseContentType,
    int? Status,
    long ResponseSizeBytes,
    string? ResourceType,
    string? Failure);
