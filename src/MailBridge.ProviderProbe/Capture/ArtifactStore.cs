using System.Security.Cryptography;
using System.Text;
using MailBridge.ProviderProbe.Model;
using MailBridge.ProviderProbe.Security;

namespace MailBridge.ProviderProbe.Capture;

/// <summary>
/// Classifies captured response bodies so they can be redacted appropriately and stored with a useful
/// file extension.
/// </summary>
internal static class BodyClassifier
{
    public static bool IsTextLikeContentType(string? contentType, string? url)
    {
        _ = url;
        string mediaType = Redactor.ExtractMediaType(contentType);
        if (mediaType.Length == 0)
        {
            return true;
        }

        if (mediaType is "message/rfc822" or "message/global")
        {
            return false;
        }

        if (mediaType.StartsWith("text/", StringComparison.Ordinal))
        {
            return true;
        }

        if (mediaType.Contains("json", StringComparison.Ordinal) || mediaType.Contains("xml", StringComparison.Ordinal))
        {
            return true;
        }

        return mediaType is "application/javascript" or "application/x-javascript" or "application/ecmascript"
            or "application/x-www-form-urlencoded" or "application/graphql";
    }

    public static BodyCategory Classify(CapturedResponse response, string url)
    {
        string mediaType = Redactor.ExtractMediaType(response.ContentType);
        string? fileName = GetFileName(response.Headers, url);
        bool emlName = fileName is not null && fileName.EndsWith(".eml", StringComparison.OrdinalIgnoreCase);

        if (mediaType == "message/rfc822" || mediaType == "message/global" || emlName)
        {
            return BodyCategory.Mime;
        }

        if (response.BodyBytes is not null
            && (mediaType == "text/plain" || mediaType.Length == 0)
            && LooksLikeHeaderBlock(response.BodyBytes))
        {
            return BodyCategory.Mime;
        }

        if (mediaType.Contains("json", StringComparison.Ordinal))
        {
            return BodyCategory.Json;
        }

        if (mediaType is "text/html" or "application/xhtml+xml")
        {
            return BodyCategory.Html;
        }

        if (mediaType.StartsWith("text/", StringComparison.Ordinal)
            || mediaType.Contains("xml", StringComparison.Ordinal)
            || mediaType.Contains("javascript", StringComparison.Ordinal)
            || mediaType.Contains("ecmascript", StringComparison.Ordinal)
            || mediaType == "application/x-www-form-urlencoded")
        {
            return BodyCategory.Text;
        }

        if (mediaType == "application/octet-stream" || IsAttachmentDisposition(response.Headers))
        {
            return BodyCategory.BinaryAttachment;
        }

        return BodyCategory.None;
    }

    public static string GetTextExtension(string? contentType)
    {
        string mediaType = Redactor.ExtractMediaType(contentType);
        if (mediaType.Contains("html", StringComparison.Ordinal))
        {
            return "html";
        }

        if (mediaType.Contains("xml", StringComparison.Ordinal))
        {
            return "xml";
        }

        if (mediaType.Contains("css", StringComparison.Ordinal))
        {
            return "css";
        }

        if (mediaType.Contains("javascript", StringComparison.Ordinal) || mediaType.Contains("ecmascript", StringComparison.Ordinal))
        {
            return "js";
        }

        if (mediaType == "text/csv")
        {
            return "csv";
        }

        return "txt";
    }

    public static string GetBinaryExtension(CapturedResponse response, string url)
    {
        string? fileName = GetFileName(response.Headers, url);
        if (fileName is not null)
        {
            string extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
            if (extension.Length is >= 1 and <= 8 && IsAlphaNumeric(extension))
            {
                return extension;
            }
        }

        return "bin";
    }

    private static bool IsAttachmentDisposition(IReadOnlyList<HeaderPair> headers)
    {
        foreach (HeaderPair header in headers)
        {
            if (string.Equals(header.Name, "content-disposition", StringComparison.OrdinalIgnoreCase)
                && header.Value.TrimStart().StartsWith("attachment", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetFileName(IReadOnlyList<HeaderPair> headers, string url)
    {
        foreach (HeaderPair header in headers)
        {
            if (!string.Equals(header.Name, "content-disposition", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int index = header.Value.IndexOf("filename=", StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                continue;
            }

            string rest = header.Value[(index + "filename=".Length)..].Trim();
            if (rest.StartsWith('"'))
            {
                int end = rest.IndexOf('"', 1);
                if (end > 1)
                {
                    return rest[1..end];
                }
            }

            int semicolon = rest.IndexOf(';');
            if (semicolon >= 0)
            {
                rest = rest[..semicolon];
            }

            rest = rest.Trim();
            if (rest.Length > 0)
            {
                return rest;
            }
        }

        string path = url;
        int query = path.IndexOf('?');
        if (query >= 0)
        {
            path = path[..query];
        }

        int hash = path.IndexOf('#');
        if (hash >= 0)
        {
            path = path[..hash];
        }

        int slash = path.LastIndexOf('/');
        string segment = slash >= 0 ? path[(slash + 1)..] : path;
        if (segment.Length == 0)
        {
            return null;
        }

        try
        {
            return Uri.UnescapeDataString(segment);
        }
        catch (UriFormatException)
        {
            return segment;
        }
    }

    private static bool LooksLikeHeaderBlock(byte[] bytes)
    {
        int length = Math.Min(bytes.Length, 4096);
        for (int i = 0; i < Math.Min(length, 64); i++)
        {
            if (bytes[i] == 0)
            {
                return false;
            }
        }

        string text = Encoding.UTF8.GetString(bytes, 0, length);
        int blank = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string separator = "\r\n";
        if (blank < 0)
        {
            blank = text.IndexOf("\n\n", StringComparison.Ordinal);
            separator = "\n";
        }

        if (blank <= 0)
        {
            return false;
        }

        string[] lines = text[..blank].Split(separator);
        if (lines.Length < 2)
        {
            return false;
        }

        bool hasHeader = false;
        foreach (string line in lines)
        {
            if (line.Length == 0)
            {
                return false;
            }

            if (line[0] is ' ' or '\t')
            {
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return false;
            }

            for (int i = 0; i < colon; i++)
            {
                char c = line[i];
                bool valid = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-';
                if (!valid)
                {
                    return false;
                }
            }

            hasHeader = true;
        }

        return hasHeader;
    }

    private static bool IsAlphaNumeric(string value)
    {
        foreach (char c in value)
        {
            bool valid = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Writes captured bodies into <c>captured-bodies/&lt;sha256&gt;.&lt;ext&gt;</c> and creates the output
/// directory layout including <c>secrets/</c>.
/// </summary>
internal sealed class ArtifactStore
{
    private readonly string _outDir;
    private readonly string _bodiesDir;

    public ArtifactStore(string outDir)
    {
        _outDir = outDir;
        _bodiesDir = Path.Combine(outDir, "captured-bodies");
        Directory.CreateDirectory(_outDir);
        Directory.CreateDirectory(_bodiesDir);
        Directory.CreateDirectory(Path.Combine(outDir, "secrets"));
    }

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public StoredBody StoreBody(byte[] storedBytes, string extension, bool verbatim, BodyCategory category)
    {
        string hash = Sha256Hex(storedBytes);
        string fileName = hash + "." + extension;
        string absolutePath = Path.Combine(_bodiesDir, fileName);
        if (!File.Exists(absolutePath))
        {
            File.WriteAllBytes(absolutePath, storedBytes);
        }

        return new StoredBody(
            "captured-bodies/" + fileName,
            hash,
            storedBytes.LongLength,
            verbatim,
            extension,
            category);
    }

    public string EnsureSecretsDirectory()
    {
        string path = Path.Combine(_outDir, "secrets");
        Directory.CreateDirectory(path);
        return path;
    }
}
