namespace MailBridge.ProviderProbe.Model;

/// <summary>
/// One discovered provider endpoint, grouped by method, host and path template.
/// </summary>
/// <param name="Method">Uppercase HTTP method.</param>
/// <param name="Path">Normalized path template such as <c>/api/message/{messageId}/raw</c>.</param>
/// <param name="Host">Host (and non-default port) where the endpoint was observed.</param>
/// <param name="Purpose">Short inferred description of what the endpoint is for.</param>
/// <param name="Auth">Auth mechanism observed: <c>none</c>, <c>cookie</c>, <c>header:&lt;name&gt;</c>, <c>bearer</c> or <c>unknown</c>.</param>
/// <param name="RequestContentType">Distinct request content types observed, comma separated, or an empty string.</param>
/// <param name="ResponseContentType">Distinct response content types observed, comma separated, or an empty string.</param>
/// <param name="StatusCodes">Distinct observed status codes in ascending order.</param>
/// <param name="ResponseSizeBytes">Largest observed response body size in bytes.</param>
/// <param name="Confidence">Either <c>observed</c> or <c>inferred</c>.</param>
/// <param name="SamplePathParams">Sampled path parameter values in the form <c>name=value</c>.</param>
/// <param name="Notes">Additional context: query parameter names, request body keys, resource types and flags.</param>
public sealed record EndpointInventoryEntry(
    string Method,
    string Path,
    string Host,
    string Purpose,
    string Auth,
    string RequestContentType,
    string ResponseContentType,
    IReadOnlyList<int> StatusCodes,
    long ResponseSizeBytes,
    string Confidence,
    IReadOnlyList<string> SamplePathParams,
    string Notes);

/// <summary>
/// The complete endpoint inventory for a capture or an inspected HAR file.
/// </summary>
/// <param name="SchemaVersion">Inventory schema version, currently 1.</param>
/// <param name="Provider">Provider label supplied by the operator, or <c>unknown</c> for inspected HAR files.</param>
/// <param name="GeneratedAtUtc">UTC timestamp when the inventory was generated.</param>
/// <param name="Source">Where the inventory came from, for example <c>capture</c> or <c>inspect:network.har</c>.</param>
/// <param name="Entries">The discovered endpoints.</param>
public sealed record EndpointInventoryDocument(
    int SchemaVersion,
    string Provider,
    DateTimeOffset GeneratedAtUtc,
    string Source,
    IReadOnlyList<EndpointInventoryEntry> Entries);
