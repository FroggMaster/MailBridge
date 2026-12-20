namespace MailBridge.ProviderProbe.Security;

/// <summary>
/// Stateless heuristics that decide whether a header name, JSON key, form field or value is sensitive.
/// All name comparisons are case-insensitive.
/// </summary>
public static class SecretDetector
{
    private static readonly HashSet<string> _sensitiveHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization",
        "proxy-authorization",
        "cookie",
        "set-cookie",
        "x-auth-token",
        "x-api-key",
        "x-csrf-token",
    };

    private static readonly string[] _sensitiveHeaderFragments = ["token", "secret", "password", "session"];

    private static readonly HashSet<string> _sensitiveJsonKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "passwd",
        "pwd",
        "token",
        "access_token",
        "refresh_token",
        "id_token",
        "secret",
        "apiKey",
        "api_key",
        "authorization",
        "cookie",
        "sessionId",
        "session_id",
        "csrf",
    };

    private static readonly HashSet<string> _sensitiveFormFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "pwd",
        "pin",
        "code",
        "otp",
    };

    private static readonly HashSet<string> _urlValuedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "location",
        "referer",
        "content-location",
    };

    /// <summary>
    /// Returns whether an HTTP header name must have its value redacted. Covers
    /// <c>authorization</c>, <c>proxy-authorization</c>, <c>cookie</c>, <c>set-cookie</c>,
    /// <c>x-auth-token</c>, <c>x-api-key</c>, <c>x-csrf-token</c> and any header name containing
    /// <c>token</c>, <c>secret</c>, <c>password</c> or <c>session</c>.
    /// </summary>
    /// <param name="name">Header name.</param>
    /// <returns><see langword="true"/> when the header value is sensitive.</returns>
    public static bool IsSensitiveHeaderName(string name)
    {
        if (_sensitiveHeaderNames.Contains(name))
        {
            return true;
        }

        foreach (string fragment in _sensitiveHeaderFragments)
        {
            if (name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns whether a header value is a URL carrying query parameters that should be redacted
    /// (<c>location</c>, <c>referer</c>, <c>content-location</c>).
    /// </summary>
    /// <param name="name">Header name.</param>
    /// <returns><see langword="true"/> when the value should be passed through URL redaction.</returns>
    public static bool IsUrlValuedHeader(string name) => _urlValuedHeaders.Contains(name);

    /// <summary>
    /// Maps a sensitive header name to the redaction kind used in <c>[REDACTED:&lt;kind&gt;]</c>.
    /// </summary>
    /// <param name="name">Header name that satisfies <see cref="IsSensitiveHeaderName"/>.</param>
    /// <returns>A short lowercase kind.</returns>
    public static string HeaderRedactionKind(string name)
    {
        string lower = name.ToLowerInvariant();
        if (lower is "cookie" or "set-cookie")
        {
            return "cookie";
        }

        if (lower is "authorization" or "proxy-authorization")
        {
            return "authorization";
        }

        if (lower.Contains("token", StringComparison.Ordinal))
        {
            return "token";
        }

        if (lower.Contains("secret", StringComparison.Ordinal))
        {
            return "secret";
        }

        if (lower.Contains("password", StringComparison.Ordinal))
        {
            return "password";
        }

        if (lower.Contains("session", StringComparison.Ordinal))
        {
            return "session";
        }

        if (lower == "x-api-key")
        {
            return "api-key";
        }

        return "header";
    }

    /// <summary>
    /// Returns whether a JSON property name must have its value redacted. Covers
    /// <c>password</c>, <c>passwd</c>, <c>pwd</c>, <c>token</c>, <c>access_token</c>, <c>refresh_token</c>,
    /// <c>id_token</c>, <c>secret</c>, <c>apiKey</c>, <c>api_key</c>, <c>authorization</c>, <c>cookie</c>,
    /// <c>sessionId</c>, <c>session_id</c> and <c>csrf</c>.
    /// </summary>
    /// <param name="key">JSON property name.</param>
    /// <returns><see langword="true"/> when the property value is sensitive.</returns>
    public static bool IsSensitiveJsonKey(string key) => _sensitiveJsonKeys.Contains(key);

    /// <summary>
    /// Maps a sensitive JSON property name to the redaction kind used in <c>[REDACTED:&lt;kind&gt;]</c>.
    /// </summary>
    /// <param name="key">JSON property name that satisfies <see cref="IsSensitiveJsonKey"/>.</param>
    /// <returns>A short lowercase kind.</returns>
    public static string JsonKeyRedactionKind(string key)
    {
        string lower = key.ToLowerInvariant();
        return lower switch
        {
            "password" or "passwd" or "pwd" => "password",
            "token" or "access_token" or "refresh_token" or "id_token" => "token",
            "secret" => "secret",
            "apikey" or "api_key" => "api-key",
            "authorization" => "authorization",
            "cookie" => "cookie",
            "sessionid" or "session_id" => "session",
            "csrf" => "csrf",
            _ => "json",
        };
    }

    /// <summary>
    /// Returns whether a form field name must have its value redacted. Covers
    /// <c>password</c>, <c>pwd</c>, <c>pin</c>, <c>code</c> and <c>otp</c>.
    /// </summary>
    /// <param name="name">Form field name.</param>
    /// <returns><see langword="true"/> when the field value is sensitive.</returns>
    public static bool IsSensitiveFormField(string name) => _sensitiveFormFields.Contains(name);

    /// <summary>
    /// Maps a sensitive form field name to the redaction kind used in <c>[REDACTED:&lt;kind&gt;]</c>.
    /// </summary>
    /// <param name="name">Form field name that satisfies <see cref="IsSensitiveFormField"/>.</param>
    /// <returns>A short lowercase kind.</returns>
    public static string FormFieldRedactionKind(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower switch
        {
            "password" or "pwd" => "password",
            "pin" => "pin",
            "code" => "code",
            "otp" => "otp",
            _ => "form",
        };
    }

    /// <summary>
    /// Returns whether a value looks like a JSON Web Token: it starts with <c>eyJ</c>, contains exactly two
    /// dots and consists only of base64url characters and dots.
    /// </summary>
    /// <param name="value">Candidate value.</param>
    /// <returns><see langword="true"/> when the value looks like a JWT.</returns>
    public static bool IsJwtLike(string value)
    {
        if (!value.StartsWith("eyJ", StringComparison.Ordinal))
        {
            return false;
        }

        int dots = 0;
        int segmentLength = 0;
        foreach (char c in value)
        {
            if (c == '.')
            {
                if (segmentLength == 0)
                {
                    return false;
                }

                dots++;
                segmentLength = 0;
                if (dots > 2)
                {
                    return false;
                }
            }
            else if (IsBase64UrlChar(c))
            {
                segmentLength++;
            }
            else
            {
                return false;
            }
        }

        return dots == 2 && segmentLength > 0;
    }

    /// <summary>
    /// Returns whether a value looks like a long hexadecimal or base64 style blob: at least 40 characters
    /// from the base64url or standard base64 alphabet, containing at least one digit. Requiring a digit keeps
    /// ordinary long words from matching.
    /// </summary>
    /// <param name="value">Candidate value.</param>
    /// <returns><see langword="true"/> when the value looks like an opaque secret blob.</returns>
    public static bool IsLongBlob(string value)
    {
        if (value.Length < 40)
        {
            return false;
        }

        bool hasDigit = false;
        foreach (char c in value)
        {
            if (c >= '0' && c <= '9')
            {
                hasDigit = true;
            }
            else if (IsBlobChar(c))
            {
                continue;
            }
            else
            {
                return false;
            }
        }

        return hasDigit;
    }

    /// <summary>
    /// Returns whether a value should be redacted purely because of its shape: a JWT or a long blob.
    /// </summary>
    /// <param name="value">Candidate value.</param>
    /// <returns><see langword="true"/> when the value looks like a JWT or an opaque secret blob.</returns>
    public static bool IsSensitiveValue(string value) => IsJwtLike(value) || IsLongBlob(value);

    private static bool IsBase64UrlChar(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '-' or '_' or '=';

    private static bool IsBlobChar(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '+' or '/' or '=' or '-' or '_';
}
