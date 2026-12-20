using System.Globalization;
using System.Text;
using MailBridge.ProviderProbe.Model;

namespace MailBridge.ProviderProbe.Analysis;

/// <summary>
/// Renders an <see cref="EndpointInventoryDocument"/> as a GitHub flavoured Markdown table.
/// </summary>
public static class InventoryMarkdown
{
    private const string TableHeader = "| Method | Path | Host | Purpose | Auth | Request Content-Type | Response Content-Type | Status Codes | Response Size (bytes) | Confidence | Sample Path Params | Notes |";
    private const string TableSeparator = "| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |";

    /// <summary>
    /// Renders the inventory as Markdown with a heading, metadata bullets and a GitHub flavoured table.
    /// </summary>
    /// <param name="document">Inventory document to render.</param>
    /// <returns>Markdown text ending with a newline.</returns>
    public static string Render(EndpointInventoryDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        StringBuilder builder = new();
        builder.Append("# Endpoint inventory: ").Append(document.Provider).Append('\n');
        builder.Append('\n');
        builder.Append("- Source: ").Append(document.Source).Append('\n');
        builder.Append("- Generated (UTC): ").Append(document.GeneratedAtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("- Inventory schema version: ").Append(document.SchemaVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("- Entries: ").Append(document.Entries.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append('\n');
        builder.Append(TableHeader).Append('\n');
        builder.Append(TableSeparator).Append('\n');

        foreach (EndpointInventoryEntry entry in document.Entries)
        {
            builder.Append("| ")
                .Append(EscapeCell(entry.Method)).Append(" | ")
                .Append(EscapeCell(entry.Path)).Append(" | ")
                .Append(EscapeCell(entry.Host)).Append(" | ")
                .Append(EscapeCell(entry.Purpose)).Append(" | ")
                .Append(EscapeCell(entry.Auth)).Append(" | ")
                .Append(EscapeCell(entry.RequestContentType)).Append(" | ")
                .Append(EscapeCell(entry.ResponseContentType)).Append(" | ")
                .Append(EscapeCell(string.Join(", ", entry.StatusCodes))).Append(" | ")
                .Append(entry.ResponseSizeBytes.ToString(CultureInfo.InvariantCulture)).Append(" | ")
                .Append(EscapeCell(entry.Confidence)).Append(" | ")
                .Append(EscapeCell(string.Join(", ", entry.SamplePathParams))).Append(" | ")
                .Append(EscapeCell(entry.Notes)).Append(" |\n");
        }

        return builder.ToString();
    }

    /// <summary>
    /// Gets the table header row used by the Markdown rendering.
    /// </summary>
    /// <returns>The header row.</returns>
    public static string GetTableHeader() => TableHeader;

    /// <summary>
    /// Gets the table separator row used by the Markdown rendering.
    /// </summary>
    /// <returns>The separator row.</returns>
    public static string GetTableSeparator() => TableSeparator;

    private static string EscapeCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "-";
        }

        return value
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }
}
