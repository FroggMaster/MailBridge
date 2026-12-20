namespace MailBridge.ProviderProbe.Model;

/// <summary>
/// A single HTTP header name and value pair, preserving order and duplicates as observed on the wire.
/// </summary>
/// <param name="Name">Header name as reported by the browser.</param>
/// <param name="Value">Header value as reported by the browser, or a redaction marker once sanitized.</param>
public sealed record HeaderPair(string Name, string Value);
