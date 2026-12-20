using System.Globalization;
using System.Text;
using MailBridge.ProviderProbe.Analysis;
using MailBridge.ProviderProbe.Model;
using MailBridge.ProviderProbe.Security;

namespace MailBridge.ProviderProbe.Capture;

internal sealed record ProbeArtifactsResult(
    EndpointInventoryDocument Inventory,
    IReadOnlyList<EmittedExchange> Exchanges,
    RedactionReportDocument RedactionReport,
    int StoredBodyCount,
    int MimeLikeCount);

/// <summary>
/// Single emission path shared by capture and selftest: redacts every exchange, stores eligible response
/// bodies, writes the sanitized HAR, the endpoint inventory (JSON and Markdown) and the redaction report.
/// </summary>
internal static class ProbeArtifactWriter
{
    public const int HarTextLimitChars = 65536;

    public static async Task<ProbeArtifactsResult> WriteAsync(
        string outDir,
        string provider,
        string source,
        IReadOnlyList<CapturedExchange> exchanges,
        DateTimeOffset generatedAtUtc,
        CancellationToken cancellationToken)
    {
        Redactor redactor = new();
        ArtifactStore store = new(outDir);
        List<EmittedExchange> emitted = [];
        int storedBodyCount = 0;
        int mimeLikeCount = 0;

        foreach (CapturedExchange exchange in exchanges.OrderBy(static item => item.Sequence))
        {
            int index = emitted.Count;
            string location = "har.entries[" + index.ToString(CultureInfo.InvariantCulture) + "]";
            CapturedRequest request = exchange.Request;

            string redactedUrl = redactor.RedactUrl(request.Url, location + ".request.url");
            IReadOnlyList<HeaderPair> redactedRequestHeaders = redactor.RedactHeaders(request.Headers, location + ".request.headers");
            string? redactedPostData = redactor.RedactPostData(request.PostData, request.PostDataContentType, location + ".request.postData");

            IReadOnlyList<HeaderPair>? redactedResponseHeaders = null;
            string? responseBodyText = null;
            string? harTextNote = null;
            StoredBody? storedBody = null;

            CapturedResponse? response = exchange.Response;
            if (response is not null)
            {
                redactedResponseHeaders = redactor.RedactHeaders(response.Headers, location + ".response.headers");
                if (response.BodyBytes is not null)
                {
                    BodyCategory category = BodyClassifier.Classify(response, request.Url);
                    if (category == BodyCategory.None)
                    {
                        harTextNote = "body type not stored: " + (response.ContentType ?? "no content type");
                    }
                    else
                    {
                        string bodyLocation = "captured-bodies[entry " + exchange.Sequence.ToString(CultureInfo.InvariantCulture) + "]";
                        storedBody = StoreAndRedactBody(store, redactor, response, request.Url, category, bodyLocation, out responseBodyText, out harTextNote);
                        storedBodyCount++;
                        if (category is BodyCategory.Mime or BodyCategory.BinaryAttachment)
                        {
                            mimeLikeCount++;
                        }
                    }
                }
                else if (response.BodySkipReason is not null)
                {
                    harTextNote = response.BodySkipReason;
                }
            }

            emitted.Add(new EmittedExchange(
                exchange,
                redactedUrl,
                redactedRequestHeaders,
                redactedPostData,
                redactedResponseHeaders,
                responseBodyText,
                harTextNote,
                storedBody));
        }

        await HarWriter.WriteAsync(Path.Combine(outDir, "network.har"), emitted, cancellationToken).ConfigureAwait(false);

        EndpointInventoryDocument inventory = InventoryBuilder.FromEmitted(provider, source, emitted, generatedAtUtc);
        await ProbeJson.WriteFileAsync(Path.Combine(outDir, "endpoint-inventory.json"), inventory, cancellationToken).ConfigureAwait(false);
        string markdown = InventoryMarkdown.Render(inventory);
        await File.WriteAllTextAsync(
            Path.Combine(outDir, "endpoint-inventory.md"),
            markdown,
            new UTF8Encoding(false),
            cancellationToken).ConfigureAwait(false);

        RedactionReportDocument redactionReport = redactor.BuildReport(generatedAtUtc);
        await ProbeJson.WriteFileAsync(Path.Combine(outDir, "redaction-report.json"), redactionReport, cancellationToken).ConfigureAwait(false);

        return new ProbeArtifactsResult(inventory, emitted, redactionReport, storedBodyCount, mimeLikeCount);
    }

    private static StoredBody StoreAndRedactBody(
        ArtifactStore store,
        Redactor redactor,
        CapturedResponse response,
        string url,
        BodyCategory category,
        string location,
        out string? harText,
        out string? harTextNote)
    {
        byte[] rawBytes = response.BodyBytes ?? [];
        harText = null;
        harTextNote = null;

        switch (category)
        {
            case BodyCategory.BinaryAttachment:
            {
                string extension = BodyClassifier.GetBinaryExtension(response, url);
                harTextNote = "binary body stored verbatim as artifact";
                return store.StoreBody(rawBytes, extension, verbatim: true, BodyCategory.BinaryAttachment);
            }

            case BodyCategory.Mime:
            {
                string text = Encoding.UTF8.GetString(rawBytes);
                string redacted = redactor.RedactMime(text, location);
                harText = LimitHarText(redacted, out harTextNote);
                return store.StoreBody(Encoding.UTF8.GetBytes(redacted), "eml", verbatim: false, BodyCategory.Mime);
            }

            case BodyCategory.Json:
            {
                string text = Encoding.UTF8.GetString(rawBytes);
                string redacted = redactor.RedactJson(text, location);
                harText = LimitHarText(redacted, out harTextNote);
                return store.StoreBody(Encoding.UTF8.GetBytes(redacted), "json", verbatim: false, BodyCategory.Json);
            }

            default:
            {
                string text = Encoding.UTF8.GetString(rawBytes);
                string redacted = redactor.RedactText(text, location);
                string extension = category == BodyCategory.Html ? "html" : BodyClassifier.GetTextExtension(response.ContentType);
                harText = LimitHarText(redacted, out harTextNote);
                return store.StoreBody(Encoding.UTF8.GetBytes(redacted), extension, verbatim: false, category);
            }
        }
    }

    private static string? LimitHarText(string text, out string? note)
    {
        if (text.Length > HarTextLimitChars)
        {
            note = "body text exceeds HAR text limit of " + HarTextLimitChars.ToString(CultureInfo.InvariantCulture) + " characters; see captured-bodies artifact";
            return null;
        }

        note = null;
        return text;
    }
}
