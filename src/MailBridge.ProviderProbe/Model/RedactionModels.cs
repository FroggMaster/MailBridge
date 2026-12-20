namespace MailBridge.ProviderProbe.Model;

/// <summary>
/// One redaction that was applied. Never stores the original secret value.
/// </summary>
/// <param name="Location">Artifact location where the redaction happened, for example <c>har.entries[3].request.headers</c>.</param>
/// <param name="Target">Name of the redacted target: header name, JSON key, form field or query parameter.</param>
/// <param name="Kind">Redaction kind used inside the replacement marker, for example <c>header</c>, <c>cookie</c>, <c>token</c>, <c>jwt</c> or <c>blob</c>.</param>
/// <param name="Replacement">The exact replacement marker written in place of the value.</param>
public sealed record RedactionEvent(string Location, string Target, string Kind, string Replacement);

/// <summary>
/// Summary of every redaction applied while emitting artifacts.
/// </summary>
/// <param name="SchemaVersion">Report schema version, currently 1.</param>
/// <param name="GeneratedAtUtc">UTC timestamp when the report was generated.</param>
/// <param name="ReplacementMarkerPattern">Description of the replacement marker format.</param>
/// <param name="TotalRedactions">Total number of redaction events.</param>
/// <param name="ByKind">Redaction counts keyed by kind.</param>
/// <param name="Events">Every individual redaction event, without original values.</param>
public sealed record RedactionReportDocument(
    int SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    string ReplacementMarkerPattern,
    int TotalRedactions,
    IReadOnlyDictionary<string, int> ByKind,
    IReadOnlyList<RedactionEvent> Events);
