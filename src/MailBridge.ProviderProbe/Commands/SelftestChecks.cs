using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailBridge.ProviderProbe.Analysis;
using MailBridge.ProviderProbe.Capture;
using MailBridge.ProviderProbe.Fake;
using MailBridge.ProviderProbe.Model;
using MailBridge.ProviderProbe.Security;

namespace MailBridge.ProviderProbe.Commands;

/// <summary>
/// Focused, in-repo assertions for the redactor, the secret detector, the inventory builder, the HAR
/// writer and reader pair and the expired auth detector. These run as part of <c>probe selftest</c>.
/// </summary>
internal static class SelftestChecks
{
    private static readonly Regex _markerRegex = new(@"^\[REDACTED:[a-z0-9-]+\]$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly IReadOnlyList<HeaderPair> _bearerHeaders = [new HeaderPair("authorization", "Bearer opaque-token-value")];

    private static readonly IReadOnlyList<HeaderPair> _cookieHeaders = [new HeaderPair("Cookie", "sid=cookie-token-value")];

    public static async Task RunAllAsync(Action<string, bool, string> check, string workDir, CancellationToken cancellationToken)
    {
        RunSecretDetectorChecks(check);
        RunRedactorChecks(check);
        RunInventoryChecks(check);
        await RunHarRoundtripCheckAsync(check, workDir, cancellationToken).ConfigureAwait(false);
        RunExpiryChecks(check);
    }

    private static string Hex64 => new string('a', 63) + "1";

    private static void RunSecretDetectorChecks(Action<string, bool, string> check)
    {
        string[] sensitiveHeaders =
        [
            "Authorization", "PROXY-AUTHORIZATION", "cookie", "Set-Cookie", "X-Auth-Token", "x-api-key",
            "X-CSRF-TOKEN", "X-My-Token", "X-Client-Secret", "X-Password", "X-Session-Id",
        ];
        string[] safeHeaders = ["Accept", "Content-Type", "User-Agent", "X-Request-Id", "Content-Length", "If-None-Match"];
        bool headersOk = sensitiveHeaders.All(SecretDetector.IsSensitiveHeaderName)
            && safeHeaders.All(name => !SecretDetector.IsSensitiveHeaderName(name));
        check("secretdetector.header-names", headersOk, "sensitive header names and *token*/*secret*/*password*/*session* fragments match; ordinary headers do not");

        string[] sensitiveKeys =
        [
            "password", "passwd", "pwd", "token", "access_token", "refresh_token", "id_token", "secret",
            "apiKey", "api_key", "authorization", "cookie", "sessionId", "session_id", "csrf",
            "PASSWORD", "ApiKey", "SESSION_ID",
        ];
        string[] safeKeys = ["subject", "folder", "messageId", "from", "to", "email", "date", "body", "challengeId"];
        bool keysOk = sensitiveKeys.All(SecretDetector.IsSensitiveJsonKey)
            && safeKeys.All(key => !SecretDetector.IsSensitiveJsonKey(key));
        check("secretdetector.json-keys", keysOk, "sensitive JSON keys match case-insensitively; ordinary keys do not");

        string[] sensitiveFields = ["password", "pwd", "pin", "code", "otp", "PASSWORD", "Otp"];
        string[] safeFields = ["email", "folder", "subject", "query", "page"];
        bool fieldsOk = sensitiveFields.All(SecretDetector.IsSensitiveFormField)
            && safeFields.All(name => !SecretDetector.IsSensitiveFormField(name));
        check("secretdetector.form-fields", fieldsOk, "password, pwd, pin, code and otp match; ordinary form fields do not");

        string jwt = FakeMail.TokenJwt;
        bool jwtOk = SecretDetector.IsJwtLike(jwt)
            && SecretDetector.IsJwtLike("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2ln")
            && !SecretDetector.IsJwtLike("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0")
            && !SecretDetector.IsJwtLike("Bearer " + jwt)
            && !SecretDetector.IsJwtLike("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2ln.extra")
            && !SecretDetector.IsJwtLike("eyJ..")
            && !SecretDetector.IsJwtLike("not.a.jwt");
        check("secretdetector.jwt", jwtOk, "eyJ prefixed three segment values are JWTs; missing, extra or non-base64 segments are not");

        string hex40 = "0123456789abcdef0123456789abcdef01234567";
        string base64Blob = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdEfGh";
        bool blobOk = SecretDetector.IsLongBlob(Hex64)
            && SecretDetector.IsLongBlob(hex40)
            && SecretDetector.IsLongBlob(base64Blob)
            && !SecretDetector.IsLongBlob(new string('a', 64))
            && !SecretDetector.IsLongBlob(hex40[..39])
            && !SecretDetector.IsLongBlob("https://example.test/" + new string('a', 40))
            && !SecretDetector.IsLongBlob("This sentence is much longer than forty characters but is not a blob.");
        check("secretdetector.long-blob", blobOk, "40+ character hex/base64 blobs with digits match; 39 characters, digit-free words, URLs and sentences do not");
    }

    private static void RunRedactorChecks(Action<string, bool, string> check)
    {
        string jwt = FakeMail.TokenJwt;
        string hex64 = Hex64;

        {
            Redactor redactor = new();
            string value = redactor.RedactHeaderValue("Authorization", "Bearer " + jwt, "unit.header");
            bool ok = value == "Bearer [REDACTED:authorization]"
                && !value.Contains(jwt, StringComparison.Ordinal)
                && redactor.Events.Count == 1
                && redactor.Events[0].Kind == "authorization"
                && redactor.Events[0].Target == "Authorization";
            check("redactor.header.authorization", ok, "Bearer scheme preserved, credential replaced: " + value);
        }

        {
            Redactor redactor = new();
            string basic = redactor.RedactHeaderValue("Proxy-Authorization", "Basic dXNlcjpwYXNzd29yZA==", "unit.header");
            string upper = redactor.RedactHeaderValue("aUtHoRiZaTiOn", "Bearer " + jwt, "unit.header");
            bool ok = basic == "Basic [REDACTED:authorization]"
                && !basic.Contains("dXNlcjpwYXNzd29yZA==", StringComparison.Ordinal)
                && upper == "Bearer [REDACTED:authorization]";
            check("redactor.header.case-insensitive", ok, "proxy authorization and mixed case header names are redacted");
        }

        {
            Redactor redactor = new();
            HeaderPair[] headers =
            [
                new("Cookie", "fake_session=" + FakeMail.SessionCookieValue + "; other=1"),
                new("Set-Cookie", "fake_session=" + FakeMail.SessionCookieValue + "; Path=/; HttpOnly"),
                new("X-Auth-Token", "auth-token-value"),
                new("X-Api-Key", "api-key-value"),
                new("X-CSRF-Token", "csrf-token-value"),
                new("X-My-Token", "my-token-value"),
                new("X-Client-Secret", "client-secret-value"),
                new("X-Password-Hash", "password-hash-value"),
                new("X-Session-Id", "session-id-value"),
                new("Accept", "application/json"),
                new("Content-Type", "application/json; charset=utf-8"),
                new("User-Agent", "probe-selftest"),
            ];
            IReadOnlyList<HeaderPair> result = redactor.RedactHeaders(headers, "unit.headers");
            string[] rawSecrets =
            [
                "auth-token-value", "api-key-value", "csrf-token-value", "my-token-value",
                "client-secret-value", "password-hash-value", "session-id-value", FakeMail.SessionCookieValue,
            ];
            bool noLeak = true;
            foreach (HeaderPair header in result)
            {
                foreach (string secret in rawSecrets)
                {
                    if (header.Value.Contains(secret, StringComparison.Ordinal))
                    {
                        noLeak = false;
                    }
                }
            }

            bool structureOk = result.Count == headers.Length
                && result[0].Value == "[REDACTED:cookie]"
                && result[1].Value == "[REDACTED:cookie]"
                && result[2].Value == "[REDACTED:token]"
                && result[3].Value == "[REDACTED:api-key]"
                && result[4].Value == "[REDACTED:token]"
                && result[5].Value == "[REDACTED:token]"
                && result[6].Value == "[REDACTED:secret]"
                && result[7].Value == "[REDACTED:password]"
                && result[8].Value == "[REDACTED:session]"
                && result[9].Value == "application/json"
                && result[10].Value == "application/json; charset=utf-8"
                && result[11].Value == "probe-selftest";
            check("redactor.headers.sensitive-set", noLeak && structureOk, "cookie, set-cookie, x-auth-token, x-api-key, x-csrf-token and wildcard header names redacted; ordinary headers preserved");
        }

        {
            Redactor redactor = new();
            string jwtValue = redactor.RedactHeaderValue("X-Trace", jwt, "unit.header");
            string blobValue = redactor.RedactHeaderValue("X-Correlation", hex64, "unit.header");
            string safeValue = redactor.RedactHeaderValue("X-Custom", "plain-value-123", "unit.header");
            bool ok = jwtValue == "[REDACTED:jwt]" && blobValue == "[REDACTED:blob]" && safeValue == "plain-value-123";
            check("redactor.headers.value-shapes", ok, "JWT and blob shaped header values redacted even for ordinary header names");
        }

        {
            Redactor redactor = new();
            string location = redactor.RedactHeaderValue("Location", "https://mail.example.test/callback?code=secret-code&state=xyz", "unit.header");
            bool ok = location.StartsWith("https://mail.example.test/callback?", StringComparison.Ordinal)
                && location.Contains("code=[REDACTED:code]", StringComparison.Ordinal)
                && location.Contains("state=xyz", StringComparison.Ordinal)
                && !location.Contains("secret-code", StringComparison.Ordinal);
            check("redactor.headers.url-valued", ok, "Location header keeps its URL structure while redacting sensitive query values: " + location);
        }

        {
            Redactor redactor = new();
            string result = redactor.RedactUrl(
                "https://mail.example.test/api/messages?folder=INBOX&token=tok123&access_token=at456&password=pw789&page=2",
                "unit.url");
            bool ok = result.StartsWith("https://mail.example.test/api/messages?", StringComparison.Ordinal)
                && result.Contains("folder=INBOX", StringComparison.Ordinal)
                && result.Contains("page=2", StringComparison.Ordinal)
                && result.Contains("token=[REDACTED:token]", StringComparison.Ordinal)
                && result.Contains("access_token=[REDACTED:token]", StringComparison.Ordinal)
                && result.Contains("password=[REDACTED:password]", StringComparison.Ordinal)
                && !result.Contains("tok123", StringComparison.Ordinal)
                && !result.Contains("at456", StringComparison.Ordinal)
                && !result.Contains("pw789", StringComparison.Ordinal);
            check("redactor.url.query-sensitive", ok, "sensitive query values redacted, folder and page preserved: " + result);
        }

        {
            Redactor redactor = new();
            string result = redactor.RedactUrl(
                "https://mail.example.test/api/session/" + jwt + "/folders/" + hex64 + "?folder=INBOX",
                "unit.url");
            bool ok = result == "https://mail.example.test/api/session/[REDACTED:jwt]/folders/[REDACTED:blob]?folder=INBOX";
            check("redactor.url.path-secrets", ok, "JWT and blob path segments replaced, folder query preserved: " + result);
        }

        {
            Redactor redactor = new();
            string result = redactor.RedactUrl("https://user:pass@mail.example.test/app", "unit.url");
            check("redactor.url.userinfo", result == "https://[REDACTED:credentials]@mail.example.test/app", "embedded userinfo replaced: " + result);
        }

        {
            Redactor plain = new();
            string ordinary = "https://mail.example.test/api/messages?folder=INBOX&since=2026-01-15T09%3A30%3A00Z&page=2";
            string kept = plain.RedactUrl(ordinary, "unit.url");
            Redactor redactor = new();
            string codeResult = redactor.RedactUrl("https://mail.example.test/oauth?code=abc123&state=xyz", "unit.url");
            bool ok = kept == ordinary
                && plain.Events.Count == 0
                && codeResult.Contains("code=[REDACTED:code]", StringComparison.Ordinal)
                && codeResult.Contains("state=xyz", StringComparison.Ordinal)
                && !codeResult.Contains("abc123", StringComparison.Ordinal);
            check("redactor.url.ordinary-and-code", ok, "ordinary URL is byte-for-byte unchanged; OAuth style code parameter is redacted: " + codeResult);
        }

        {
            Redactor redactor = new();
            string json = """
                {
                  "email": "probe-selftest@example.test",
                  "password": "json-password-1",
                  "passwd": "json-passwd-2",
                  "pwd": "json-pwd-3",
                  "token": "json-token-4",
                  "access_token": "json-access-5",
                  "refresh_token": "json-refresh-6",
                  "id_token": "json-id-7",
                  "secret": "json-secret-8",
                  "apiKey": "json-apikey-9",
                  "api_key": "json-apikey-10",
                  "authorization": "json-auth-11",
                  "cookie": "json-cookie-12",
                  "sessionId": "json-session-13",
                  "session_id": "json-session-14",
                  "csrf": "json-csrf-15",
                  "TOKEN": "json-upper-16",
                  "subject": "Probe harness self test message",
                  "folder": "INBOX",
                  "messageId": 1001,
                  "nested": { "items": [ { "pwd": "nested-pwd-17", "title": "kept title" } ] }
                }
                """;
            string redacted = redactor.RedactJson(json, "unit.json");
            using JsonDocument document = JsonDocument.Parse(redacted);
            JsonElement root = document.RootElement;
            bool keyed = root.GetProperty("password").GetString() == "[REDACTED:password]"
                && root.GetProperty("passwd").GetString() == "[REDACTED:password]"
                && root.GetProperty("pwd").GetString() == "[REDACTED:password]"
                && root.GetProperty("token").GetString() == "[REDACTED:token]"
                && root.GetProperty("access_token").GetString() == "[REDACTED:token]"
                && root.GetProperty("refresh_token").GetString() == "[REDACTED:token]"
                && root.GetProperty("id_token").GetString() == "[REDACTED:token]"
                && root.GetProperty("secret").GetString() == "[REDACTED:secret]"
                && root.GetProperty("apiKey").GetString() == "[REDACTED:api-key]"
                && root.GetProperty("api_key").GetString() == "[REDACTED:api-key]"
                && root.GetProperty("authorization").GetString() == "[REDACTED:authorization]"
                && root.GetProperty("cookie").GetString() == "[REDACTED:cookie]"
                && root.GetProperty("sessionId").GetString() == "[REDACTED:session]"
                && root.GetProperty("session_id").GetString() == "[REDACTED:session]"
                && root.GetProperty("csrf").GetString() == "[REDACTED:csrf]"
                && root.GetProperty("TOKEN").GetString() == "[REDACTED:token]";
            bool nested = root.GetProperty("nested").GetProperty("items")[0].GetProperty("pwd").GetString() == "[REDACTED:password]";
            bool preserved = root.GetProperty("subject").GetString() == "Probe harness self test message"
                && root.GetProperty("folder").GetString() == "INBOX"
                && root.GetProperty("messageId").GetInt32() == 1001
                && root.GetProperty("nested").GetProperty("items")[0].GetProperty("title").GetString() == "kept title"
                && root.GetProperty("email").GetString() == "probe-selftest@example.test";
            bool noRaw = !redacted.Contains("json-password-1", StringComparison.Ordinal)
                && !redacted.Contains("json-token-4", StringComparison.Ordinal)
                && !redacted.Contains("json-upper-16", StringComparison.Ordinal)
                && !redacted.Contains("nested-pwd-17", StringComparison.Ordinal);
            check("redactor.json.sensitive-keys", keyed && nested && preserved && noRaw, "16 sensitive JSON keys redacted case-insensitively at any depth; subject, folder, messageId, email and title preserved");
        }

        {
            Redactor redactor = new();
            string json = "{\"note\": \"" + jwt + "\", \"digest\": \"" + hex64 + "\", \"subject\": \"Quarterly compiler notes\", \"folder\": \"INBOX\"}";
            string redacted = redactor.RedactJson(json, "unit.json");
            using JsonDocument document = JsonDocument.Parse(redacted);
            bool ok = document.RootElement.GetProperty("note").GetString() == "[REDACTED:jwt]"
                && document.RootElement.GetProperty("digest").GetString() == "[REDACTED:blob]"
                && document.RootElement.GetProperty("subject").GetString() == "Quarterly compiler notes"
                && document.RootElement.GetProperty("folder").GetString() == "INBOX";
            check("redactor.json.value-shapes", ok, "JWT and blob shaped JSON string values redacted; subject and folder preserved");
        }

        {
            Redactor redactor = new();
            string malformed = "{\"password\": \"unterminated-pw\", \"note\": \"" + jwt + "\"";
            string redacted = redactor.RedactJson(malformed, "unit.json");
            bool ok = !redacted.Contains(jwt, StringComparison.Ordinal) && redacted.Contains("[REDACTED:jwt]", StringComparison.Ordinal);
            check("redactor.json.malformed-fallback", ok, "malformed JSON falls back to text scanning and still removes the JWT");
        }

        {
            Redactor redactor = new();
            string body = "email=probe%40example.test&password=form-password-1&pwd=form-pwd-2&pin=4321&code=654321&otp=112233&folder=INBOX";
            string redacted = redactor.RedactFormBody(body, "unit.form");
            bool ok = redacted.Contains("email=probe%40example.test", StringComparison.Ordinal)
                && redacted.Contains("folder=INBOX", StringComparison.Ordinal)
                && redacted.Contains("password=[REDACTED:password]", StringComparison.Ordinal)
                && redacted.Contains("pwd=[REDACTED:password]", StringComparison.Ordinal)
                && redacted.Contains("pin=[REDACTED:pin]", StringComparison.Ordinal)
                && redacted.Contains("code=[REDACTED:code]", StringComparison.Ordinal)
                && redacted.Contains("otp=[REDACTED:otp]", StringComparison.Ordinal)
                && !redacted.Contains("form-password-1", StringComparison.Ordinal)
                && !redacted.Contains("654321", StringComparison.Ordinal)
                && !redacted.Contains("112233", StringComparison.Ordinal);
            check("redactor.form.fields", ok, "password, pwd, pin, code and otp redacted; email and folder preserved: " + redacted);
        }

        {
            Redactor redactor = new();
            string redacted = redactor.RedactFormBody("token=form-token-1&csrf=form-csrf-2&blob=" + hex64 + "&folder=INBOX", "unit.form");
            bool ok = redacted.Contains("token=[REDACTED:token]", StringComparison.Ordinal)
                && redacted.Contains("csrf=[REDACTED:csrf]", StringComparison.Ordinal)
                && redacted.Contains("blob=[REDACTED:blob]", StringComparison.Ordinal)
                && redacted.Contains("folder=INBOX", StringComparison.Ordinal)
                && !redacted.Contains(hex64, StringComparison.Ordinal)
                && !redacted.Contains("form-token-1", StringComparison.Ordinal);
            check("redactor.form.token-and-blob", ok, "token and csrf named form fields and blob values redacted");
        }

        {
            Redactor redactor = new();
            string jsonResult = redactor.RedactPostData("{\"password\":\"dispatch-pw\",\"email\":\"probe-selftest@example.test\"}", "application/json; charset=utf-8", "unit.post") ?? string.Empty;
            string formResult = redactor.RedactPostData("password=dispatch-pw&email=probe%40example.test", "application/x-www-form-urlencoded", "unit.post") ?? string.Empty;
            string textResult = redactor.RedactPostData("Authorization: Bearer " + jwt, "text/plain", "unit.post") ?? string.Empty;
            bool ok = jsonResult.Contains("\"password\": \"[REDACTED:password]\"", StringComparison.Ordinal)
                && formResult.Contains("password=[REDACTED:password]", StringComparison.Ordinal)
                && textResult.Contains("[REDACTED:jwt]", StringComparison.Ordinal)
                && !jsonResult.Contains("dispatch-pw", StringComparison.Ordinal)
                && !formResult.Contains("dispatch-pw", StringComparison.Ordinal)
                && !textResult.Contains(jwt, StringComparison.Ordinal);
            check("redactor.postdata.dispatch", ok, "JSON, form and free-text post data routed to the right redaction rules");
        }

        {
            Redactor redactor = new();
            string text = "before " + jwt + " middle " + hex64 + " after plain-value-123";
            string redacted = redactor.RedactText(text, "unit.text");
            bool ok = redacted == "before [REDACTED:jwt] middle [REDACTED:blob] after plain-value-123" && redactor.Events.Count == 2;
            check("redactor.text.scan", ok, "embedded JWT and blob substrings replaced, ordinary text untouched: " + redacted);
        }

        {
            Redactor redactor = new();
            string bodyLine = "SGVsbG8gZnJvbSB0aGUgZmFrZSB3ZWJtYWlsIHNlcnZlcg==" + new string('A', 60) + "0";
            string message = "From: Ada Lovelace <ada@example.test>\r\nSubject: Probe MIME test\r\nAuthorization: Bearer " + jwt
                + "\r\nX-Api-Key: mime-api-key-123\r\nMIME-Version: 1.0\r\nContent-Type: text/plain\r\n\r\n" + bodyLine + "\r\n";
            string redacted = redactor.RedactMime(message, "unit.mime");
            string[] parts = redacted.Split("\r\n\r\n", 2);
            bool headerOk = parts.Length == 2
                && parts[0].Contains("Subject: Probe MIME test", StringComparison.Ordinal)
                && parts[0].Contains("Authorization: [REDACTED:authorization]", StringComparison.Ordinal)
                && parts[0].Contains("X-Api-Key: [REDACTED:api-key]", StringComparison.Ordinal)
                && !parts[0].Contains(jwt, StringComparison.Ordinal)
                && !parts[0].Contains("mime-api-key-123", StringComparison.Ordinal);
            bool bodyOk = parts.Length == 2 && parts[1] == bodyLine + "\r\n";
            check("redactor.mime.headers-only", headerOk && bodyOk, "MIME header lines redacted; body after the blank line preserved exactly");
        }

        {
            Redactor redactor = new();
            _ = redactor.RedactHeaderValue("Authorization", "Bearer report-secret-1", "unit.report");
            _ = redactor.RedactJson("{\"password\":\"report-secret-2\",\"note\":\"" + jwt + "\"}", "unit.report");
            _ = redactor.RedactUrl("https://mail.example.test/x?token=report-secret-3", "unit.report");
            RedactionReportDocument report = redactor.BuildReport(DateTimeOffset.UtcNow);
            string reportJson = ProbeJson.Serialize(report);
            bool markersOk = report.Events.All(item => _markerRegex.IsMatch(item.Replacement));
            bool noSecrets = !reportJson.Contains("report-secret-1", StringComparison.Ordinal)
                && !reportJson.Contains("report-secret-2", StringComparison.Ordinal)
                && !reportJson.Contains("report-secret-3", StringComparison.Ordinal)
                && !reportJson.Contains(jwt, StringComparison.Ordinal);
            bool countsOk = report.TotalRedactions == report.Events.Count
                && report.Events.Count >= 4
                && report.ByKind.ContainsKey("authorization")
                && report.ByKind.ContainsKey("password")
                && report.ByKind.ContainsKey("token");
            check("redactor.report.events", markersOk && noSecrets && countsOk, "redaction events use [REDACTED:<kind>] markers and never store original values (" + report.TotalRedactions.ToString(CultureInfo.InvariantCulture) + " events)");
        }
    }

    private static void RunInventoryChecks(Action<string, bool, string> check)
    {
        {
            IReadOnlyList<InventorySample> samples =
            [
                Sample("GET", "https://mail.example.test/api/folders", _bearerHeaders),
                Sample("GET", "https://mail.example.test/api/messages?folder=INBOX", _bearerHeaders, size: 300),
                Sample("GET", "https://mail.example.test/api/messages?folder=INBOX&since=2026-01-15T09%3A30%3A00Z", _bearerHeaders, size: 500),
                Sample("GET", "https://mail.example.test/api/message/1001", _bearerHeaders, size: 120),
                Sample("GET", "https://mail.example.test/api/message/1001/raw", _bearerHeaders, responseContentType: "message/rfc822", size: 1024),
                Sample("GET", "https://mail.example.test/api/message/1001/attachment/0", _bearerHeaders, responseContentType: "application/octet-stream", size: 2048),
                Sample("GET", "https://mail.example.test/api/threads/3f2504e0-4f89-11d3-9a0c-0305e82c3301", _bearerHeaders),
            ];
            EndpointInventoryDocument document = InventoryBuilder.Build("mail.com", "unit", samples);
            string serialized = ProbeJson.Serialize(document);
            EndpointInventoryEntry? raw = document.Entries.FirstOrDefault(entry => entry.Method == "GET" && entry.Path == "/api/message/{messageId}/raw");
            EndpointInventoryEntry? attachment = document.Entries.FirstOrDefault(entry => entry.Method == "GET" && entry.Path == "/api/message/{messageId}/attachment/{attachmentId}");
            EndpointInventoryEntry? messages = document.Entries.FirstOrDefault(entry => entry.Method == "GET" && entry.Path == "/api/messages");
            EndpointInventoryEntry? thread = document.Entries.FirstOrDefault(entry => entry.Method == "GET" && entry.Path == "/api/threads/{threadId}");
            bool ok = raw is not null && attachment is not null && messages is not null && thread is not null
                && raw.Host == "mail.example.test"
                && raw.Purpose == "fetch raw message"
                && raw.Auth == "bearer"
                && raw.SamplePathParams.Contains("messageId=1001")
                && raw.ResponseContentType == "message/rfc822"
                && raw.StatusCodes.SequenceEqual([200])
                && raw.Confidence == "observed"
                && raw.ResponseSizeBytes == 1024
                && attachment.SamplePathParams.Contains("attachmentId=0")
                && attachment.SamplePathParams.Contains("messageId=1001")
                && attachment.Purpose == "fetch attachment"
                && attachment.Notes.Contains("binary attachment response", StringComparison.Ordinal)
                && messages.Notes.Contains("query: folder, since", StringComparison.Ordinal)
                && messages.Notes.Contains("resource types: fetch", StringComparison.Ordinal)
                && messages.ResponseSizeBytes == 500
                && messages.StatusCodes.Count == 1
                && thread.SamplePathParams.Contains("threadId=3f2504e0-4f89-11d3-9a0c-0305e82c3301")
                && !serialized.Contains("opaque-token-value", StringComparison.Ordinal)
                && !serialized.Contains("Bearer", StringComparison.Ordinal);
            check("inventory.templates", ok, "path templates, contextual placeholders, sample params, query notes and grouping verified (" + document.Entries.Count.ToString(CultureInfo.InvariantCulture) + " entries)");
        }

        {
            string jwt = FakeMail.TokenJwt;
            string raw = "https://mail.example.test/api/session/" + jwt + "/data";
            string redacted = "https://mail.example.test/api/session/[REDACTED:jwt]/data";
            EndpointInventoryDocument document = InventoryBuilder.Build(
                "mail.com",
                "unit",
                [Sample("GET", raw, _bearerHeaders, redactedUrl: redacted)]);
            EndpointInventoryEntry entry = document.Entries[0];
            string serialized = ProbeJson.Serialize(document);
            bool ok = entry.Path == "/api/session/{token}/data"
                && entry.SamplePathParams.Contains("token=[redacted]")
                && !serialized.Contains(jwt, StringComparison.Ordinal)
                && !serialized.Contains("[REDACTED:jwt]", StringComparison.Ordinal);
            check("inventory.redacted-path-segments", ok, "redacted path segments become {token} without leaking the original value");
        }

        {
            IReadOnlyList<InventorySample> samples =
            [
                Sample("GET", "https://h.test/auth/bearer", _bearerHeaders, responseContentType: null),
                Sample("GET", "https://h.test/auth/cookie", _cookieHeaders, responseContentType: null),
                Sample("GET", "https://h.test/auth/apikey", [new HeaderPair("X-Api-Key", "key-value")], responseContentType: null),
                Sample("GET", "https://h.test/auth/basic", [new HeaderPair("Authorization", "Basic dXNlcjpwYXNz")], responseContentType: null),
                Sample("GET", "https://h.test/auth/none", [new HeaderPair("Accept", "application/json")], responseContentType: null),
                Sample("GET", "https://h.test/auth/unknown", null, responseContentType: null),
            ];
            EndpointInventoryDocument document = InventoryBuilder.Build("unit", "unit", samples);
            string AuthOf(string path) => document.Entries.First(entry => entry.Path == path).Auth;
            bool ok = AuthOf("/auth/bearer") == "bearer"
                && AuthOf("/auth/cookie") == "cookie"
                && AuthOf("/auth/apikey") == "header:x-api-key"
                && AuthOf("/auth/basic") == "header:authorization"
                && AuthOf("/auth/none") == "none"
                && AuthOf("/auth/unknown") == "unknown";
            check("inventory.auth-detection", ok, "bearer, cookie, header:<name>, none and unknown auth schemes detected");
        }

        {
            IReadOnlyList<InventorySample> samples =
            [
                Sample("POST", "https://h.test/api/login", requestContentType: "application/json", requestBody: "{\"email\":\"a@b.test\",\"password\":\"pw\"}"),
                Sample("GET", "https://h.test/login", responseContentType: "text/html"),
                Sample("GET", "https://h.test/api/folders"),
                Sample("GET", "https://h.test/api/messages"),
                Sample("GET", "https://h.test/api/message/1001"),
                Sample("GET", "https://h.test/api/message/1001/raw", responseContentType: "message/rfc822"),
                Sample("GET", "https://h.test/api/message/1001/attachment/0", responseContentType: "application/octet-stream"),
                Sample("POST", "https://h.test/api/send", requestContentType: "application/json", requestBody: "{\"to\":\"a@b.test\",\"subject\":\"s\",\"body\":\"b\"}"),
                Sample("GET", "https://h.test/api/challenge"),
                Sample("POST", "https://h.test/api/challenge/verify", requestContentType: "application/json", requestBody: "{\"challengeId\":\"x\",\"code\":\"1\"}"),
                Sample("GET", "https://h.test/app", responseContentType: "text/html"),
            ];
            EndpointInventoryDocument document = InventoryBuilder.Build("unit", "unit", samples, DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
            string PurposeOf(string method, string path) => document.Entries.First(entry => entry.Method == method && entry.Path == path).Purpose;
            bool ok = PurposeOf("POST", "/api/login") == "authenticate session"
                && PurposeOf("GET", "/login") == "login page"
                && PurposeOf("GET", "/api/folders") == "list folders"
                && PurposeOf("GET", "/api/messages") == "list messages"
                && PurposeOf("GET", "/api/message/{messageId}") == "get message details"
                && PurposeOf("GET", "/api/message/{messageId}/raw") == "fetch raw message"
                && PurposeOf("GET", "/api/message/{messageId}/attachment/{attachmentId}") == "fetch attachment"
                && PurposeOf("POST", "/api/send") == "send message"
                && PurposeOf("GET", "/api/challenge") == "fetch authentication challenge"
                && PurposeOf("POST", "/api/challenge/verify") == "verify authentication challenge"
                && PurposeOf("GET", "/app") == "page navigation";
            check("inventory.purpose-inference", ok, "purpose phrases inferred from method, path and content type");
        }

        {
            IReadOnlyList<InventorySample> samples =
            [
                Sample("POST", "https://h.test/api/login", _bearerHeaders, "application/json", "{\"email\":\"probe-selftest@example.test\",\"password\":\"unit-secret-pw\"}"),
                Sample("POST", "https://h.test/api/send", _bearerHeaders, "application/x-www-form-urlencoded", "to=ada%40example.test&subject=hello&body=msg"),
            ];
            EndpointInventoryDocument document = InventoryBuilder.Build("unit", "unit", samples);
            string serialized = ProbeJson.Serialize(document);
            EndpointInventoryEntry login = document.Entries.First(entry => entry.Path == "/api/login");
            EndpointInventoryEntry send = document.Entries.First(entry => entry.Path == "/api/send");
            bool ok = login.Notes.Contains("request body keys: email, password", StringComparison.Ordinal)
                && send.Notes.Contains("request body keys: body, subject, to", StringComparison.Ordinal)
                && !serialized.Contains("unit-secret-pw", StringComparison.Ordinal)
                && !serialized.Contains("probe-selftest@example.test", StringComparison.Ordinal)
                && !serialized.Contains("ada%40example.test", StringComparison.Ordinal)
                && !serialized.Contains("opaque-token-value", StringComparison.Ordinal);
            check("inventory.notes.request-body-keys", ok, "request body key names listed in notes; body values never emitted");
        }

        {
            EndpointInventoryDocument document = new(
                1,
                "mail.com",
                DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture),
                "capture",
                [
                    new EndpointInventoryEntry(
                        "GET",
                        "/api/messages",
                        "mail.example.test",
                        "list messages",
                        "bearer",
                        "application/json",
                        "application/json",
                        [200, 304],
                        500,
                        "observed",
                        ["page=2"],
                        "query: folder | since"),
                ]);
            string markdown = InventoryMarkdown.Render(document);
            string[] lines = markdown.Split('\n');
            int headerIndex = Array.FindIndex(lines, line => line.StartsWith("| Method | Path | Host |", StringComparison.Ordinal));
            bool tableOk = headerIndex >= 0
                && lines.Length > headerIndex + 2
                && lines[headerIndex + 1].StartsWith("| --- |", StringComparison.Ordinal)
                && lines[headerIndex + 2].Contains("query: folder \\| since", StringComparison.Ordinal)
                && lines[headerIndex + 2].Contains("| 200, 304 |", StringComparison.Ordinal)
                && markdown.Contains("# Endpoint inventory: mail.com", StringComparison.Ordinal);
            string json = ProbeJson.Serialize(document);
            string[] required =
            [
                "\"method\"", "\"path\"", "\"host\"", "\"purpose\"", "\"auth\"", "\"requestContentType\"",
                "\"responseContentType\"", "\"statusCodes\"", "\"responseSizeBytes\"", "\"confidence\"",
                "\"samplePathParams\"", "\"notes\"", "\"entries\"",
            ];
            bool jsonOk = required.All(token => json.Contains(token, StringComparison.Ordinal));
            check("inventory.markdown-and-json-schema", tableOk && jsonOk, "GitHub flavoured Markdown table has header and separator rows; JSON entries contain every schema field");
        }
    }

    private static async Task RunHarRoundtripCheckAsync(Action<string, bool, string> check, string workDir, CancellationToken cancellationToken)
    {
        try
        {
            string dir = Path.Combine(workDir, "unit-har");
            Directory.CreateDirectory(dir);
            List<CapturedExchange> raw =
            [
                UnitExchange(0, "GET", "https://mail.example.test/api/folders", _bearerHeaders, null, null, 200, "application/json", 120),
                UnitExchange(1, "POST", "https://mail.example.test/api/login", [], "application/json", "{\"email\":\"a@b.test\",\"password\":\"har-pw-1\"}", 200, "application/json", 90),
                UnitExchange(2, "GET", "https://mail.example.test/api/message/1001/raw", _bearerHeaders, null, null, 200, "message/rfc822", 700),
            ];
            Redactor redactor = new();
            List<EmittedExchange> emitted = [];
            for (int i = 0; i < raw.Count; i++)
            {
                CapturedExchange exchange = raw[i];
                string location = "har.entries[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                emitted.Add(new EmittedExchange(
                    exchange,
                    redactor.RedactUrl(exchange.Request.Url, location + ".request.url"),
                    redactor.RedactHeaders(exchange.Request.Headers, location + ".request.headers"),
                    redactor.RedactPostData(exchange.Request.PostData, exchange.Request.PostDataContentType, location + ".request.postData"),
                    exchange.Response is null ? null : redactor.RedactHeaders(exchange.Response.Headers, location + ".response.headers"),
                    null,
                    null,
                    null));
            }

            string harPath = Path.Combine(dir, "unit.har");
            await HarWriter.WriteAsync(harPath, emitted, cancellationToken).ConfigureAwait(false);
            string harJson = await File.ReadAllTextAsync(harPath, cancellationToken).ConfigureAwait(false);
            using JsonDocument harDocument = JsonDocument.Parse(harJson);
            bool harOk = harDocument.RootElement.GetProperty("log").GetProperty("version").GetString() == "1.2"
                && harDocument.RootElement.GetProperty("log").GetProperty("entries").GetArrayLength() == 3
                && !harJson.Contains("har-pw-1", StringComparison.Ordinal)
                && !harJson.Contains("opaque-token-value", StringComparison.Ordinal);

            IReadOnlyList<InventorySample> samples = HarReader.ReadSamples(harPath);
            EndpointInventoryDocument inspected = InventoryBuilder.Build("unknown", "inspect:unit.har", samples);
            EndpointInventoryEntry? folders = inspected.Entries.FirstOrDefault(entry => entry.Method == "GET" && entry.Path == "/api/folders");
            bool inventoryOk = inspected.Entries.Count == 3
                && folders is not null
                && folders.Auth == "bearer"
                && folders.Purpose == "list folders"
                && inspected.Entries.Any(entry => entry.Path == "/api/message/{messageId}/raw" && entry.ResponseContentType == "message/rfc822")
                && inspected.Entries.Any(entry => entry.Method == "POST" && entry.Path == "/api/login" && entry.Notes.Contains("request body keys: email, password", StringComparison.Ordinal));
            check("har.roundtrip.inspect", harOk && inventoryOk, "HAR 1.2 written, redacted, re-read by HarReader and rebuilt into the same inventory shape");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            check("har.roundtrip.inspect", false, "HAR roundtrip failed: " + ex.Message);
        }
    }

    private static void RunExpiryChecks(Action<string, bool, string> check)
    {
        IReadOnlyList<CapturedExchange> exchanges =
        [
            UnitExchange(0, "GET", "https://mail.example.test/api/folders", _bearerHeaders, null, null, 200, "application/json", 50),
            UnitExchange(1, "GET", "https://mail.example.test/api/messages?token=leak-me-1", _bearerHeaders, null, null, 401, "application/json", 20),
            UnitExchange(2, "POST", "https://mail.example.test/api/send", _bearerHeaders, "application/json", "{\"to\":\"a@b.test\"}", 403, "application/json", 20),
            UnitExchange(3, "GET", "https://mail.example.test/api/message/1/raw", _bearerHeaders, null, null, 404, "message/rfc822", 0),
        ];
        IReadOnlyList<SessionExpiryIndicator> indicators = ExpiredAuthDetector.FromExchanges(exchanges);
        string? firstUrl = indicators.Count == 2 ? indicators[0].Url : null;
        bool exchangeOk = indicators.Count == 2
            && indicators[0].Status == 401
            && indicators[0].Method == "GET"
            && firstUrl is not null
            && firstUrl.Contains("token=[REDACTED:token]", StringComparison.Ordinal)
            && !firstUrl.Contains("leak-me-1", StringComparison.Ordinal)
            && indicators[1].Status == 403
            && indicators[1].Method == "POST"
            && indicators[1].Url == "https://mail.example.test/api/send";
        check("expiry.from-exchanges", exchangeOk, "HTTP 401 and 403 responses become expiry indicators; 404 is ignored and URLs are redacted");

        IReadOnlyList<SessionExpiryIndicator> form = ExpiredAuthDetector.FromPage(passwordFieldVisible: true, "https://mail.example.test/app", DateTimeOffset.UtcNow);
        IReadOnlyList<SessionExpiryIndicator> loginUrl = ExpiredAuthDetector.FromPage(passwordFieldVisible: false, "https://mail.example.test/login", DateTimeOffset.UtcNow);
        IReadOnlyList<SessionExpiryIndicator> healthy = ExpiredAuthDetector.FromPage(passwordFieldVisible: false, "https://mail.example.test/app/inbox", DateTimeOffset.UtcNow);
        bool pageOk = form.Count == 1 && form[0].Kind == "login-form"
            && loginUrl.Count == 1 && loginUrl[0].Kind == "login-url"
            && healthy.Count == 0;
        check("expiry.from-page", pageOk, "visible password field and login URL become expiry indicators; a healthy page is not");
    }

    private static InventorySample Sample(
        string method,
        string url,
        IReadOnlyList<HeaderPair>? headers = null,
        string? requestContentType = null,
        string? requestBody = null,
        int? status = 200,
        string? responseContentType = "application/json",
        long size = 100,
        string? resourceType = "fetch",
        string? failure = null,
        string? redactedUrl = null)
    {
        return new InventorySample(
            method,
            url,
            redactedUrl ?? url,
            headers,
            requestContentType,
            requestBody,
            responseContentType,
            status,
            size,
            resourceType,
            failure);
    }

    private static CapturedExchange UnitExchange(
        int sequence,
        string method,
        string url,
        IReadOnlyList<HeaderPair> requestHeaders,
        string? requestContentType,
        string? requestBody,
        int status,
        string responseContentType,
        long responseSize)
    {
        List<HeaderPair> headers = [.. requestHeaders];
        if (requestContentType is not null)
        {
            headers.Add(new HeaderPair("content-type", requestContentType));
        }

        CapturedRequest request = new(method, url, "fetch", false, headers, requestBody, requestContentType);
        CapturedResponse response = new(
            status,
            status == 200 ? "OK" : "Error",
            responseContentType,
            [new HeaderPair("content-type", responseContentType)],
            responseSize,
            null,
            "synthetic unit sample");
        return new CapturedExchange(sequence, DateTimeOffset.UtcNow, 12.5, request, response, null);
    }
}
