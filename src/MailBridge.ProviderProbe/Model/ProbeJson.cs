using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailBridge.ProviderProbe.Model;

/// <summary>
/// Shared JSON serialization settings for every artifact written by the probe.
/// </summary>
public static class ProbeJson
{
    /// <summary>
    /// Gets the serializer options used for all probe artifacts: indented output, camelCase property names
    /// and relaxed escaping so redaction markers such as <c>[REDACTED:header]</c> stay readable.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Serializes a value using <see cref="Options"/>.
    /// </summary>
    /// <typeparam name="T">Type of the value.</typeparam>
    /// <param name="value">Value to serialize.</param>
    /// <returns>Indented JSON text.</returns>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>
    /// Deserializes a value using <see cref="Options"/>.
    /// </summary>
    /// <typeparam name="T">Type to deserialize.</typeparam>
    /// <param name="json">JSON text.</param>
    /// <returns>The deserialized value, or <see langword="null"/> when the input is <c>null</c>.</returns>
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>
    /// Serializes a value using <see cref="Options"/> and writes it to a file as UTF-8 without BOM.
    /// </summary>
    /// <typeparam name="T">Type of the value.</typeparam>
    /// <param name="path">Absolute destination path. Parent directories must already exist.</param>
    /// <param name="value">Value to serialize.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the file has been written.</returns>
    public static async Task WriteFileAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        string json = Serialize(value);
        await File.WriteAllTextAsync(path, json + Environment.NewLine, new System.Text.UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }
}
