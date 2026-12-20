using System.Text;
using System.Text.Json;
using MailBridge.ProviderProbe.Analysis;
using MailBridge.ProviderProbe.Capture;
using MailBridge.ProviderProbe.Logging;
using MailBridge.ProviderProbe.Model;

namespace MailBridge.ProviderProbe.Commands;

internal sealed record InspectOptions(string HarPath, string? OutDir);

/// <summary>
/// Implements <c>probe inspect --har &lt;file.har&gt; [--out &lt;dir&gt;]</c>: reads a HAR file and rebuilds
/// the endpoint inventory without launching a browser.
/// </summary>
internal static class InspectCommand
{
    public static async Task<int> RunAsync(InspectOptions options, CancellationToken cancellationToken, TextWriter? output = null)
    {
        TextWriter writer = output ?? Console.Out;
        string harPath = Path.GetFullPath(options.HarPath);
        if (!File.Exists(harPath))
        {
            ProbeLog.Error("Inspect", "HAR file not found: " + harPath);
            return 1;
        }

        IReadOnlyList<InventorySample> samples;
        try
        {
            samples = HarReader.ReadSamples(harPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            ProbeLog.Error("Inspect", "Failed to read HAR file: " + ex.Message);
            return 1;
        }

        string source = "inspect:" + Path.GetFileName(harPath);
        EndpointInventoryDocument inventory = InventoryBuilder.Build("unknown", source, samples);
        string markdown = InventoryMarkdown.Render(inventory);

        if (!string.IsNullOrWhiteSpace(options.OutDir))
        {
            string outDir = Path.GetFullPath(options.OutDir);
            Directory.CreateDirectory(outDir);
            await ProbeJson.WriteFileAsync(Path.Combine(outDir, "endpoint-inventory.json"), inventory, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                Path.Combine(outDir, "endpoint-inventory.md"),
                markdown,
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
            ProbeLog.Info("Inspect", "Wrote endpoint-inventory.json and endpoint-inventory.md to " + outDir);
        }

        writer.Write(markdown);
        writer.Flush();
        ProbeLog.Info(
            "Inspect",
            "Built inventory with " + inventory.Entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " endpoints from " + samples.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " HAR entries.");
        return 0;
    }
}
