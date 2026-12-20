using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MailBridge.ProviderProbe.Logging;

namespace MailBridge.ProviderProbe.Fake;

internal sealed record FakeHttpRequest(
    string Method,
    string Target,
    string Path,
    IReadOnlyDictionary<string, string> Query,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body);

internal sealed class FakeHttpResponse
{
    public FakeHttpResponse(int status, string reason, IReadOnlyList<KeyValuePair<string, string>> headers, byte[] body)
    {
        Status = status;
        Reason = reason;
        Headers = headers;
        Body = body;
    }

    public int Status { get; }

    public string Reason { get; }

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }

    public byte[] Body { get; }
}

/// <summary>
/// Minimal HTTP/1.1 server built directly on <see cref="TcpListener"/> so the selftest needs no URL ACL,
/// no admin rights and no internet access. It serves the fake webmail fixtures from <see cref="FakeMail"/>
/// on <c>http://127.0.0.1:&lt;ephemeral port&gt;</c>.
/// </summary>
internal sealed class FakeWebmailServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 65536;
    private const int MaxBodyBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sync = new();
    private readonly List<Task> _clients = [];
    private readonly List<string> _requestLog = [];
    private Task? _acceptLoop;

    private FakeWebmailServer(TcpListener listener)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        BaseUrl = "http://127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture);
    }

    public int Port { get; }

    public string BaseUrl { get; }

    public IReadOnlyList<string> RequestLog
    {
        get
        {
            lock (_sync)
            {
                return _requestLog.ToArray();
            }
        }
    }

    public static FakeWebmailServer Start()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        FakeWebmailServer server = new(listener);
        server._acceptLoop = Task.Run(() => server.AcceptLoopAsync(server._cts.Token), CancellationToken.None);
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();

        Task? acceptLoop = _acceptLoop;
        if (acceptLoop is not null)
        {
            try
            {
                await acceptLoop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
            }
            catch (AggregateException)
            {
            }
        }

        Task[] clients;
        lock (_sync)
        {
            clients = _clients.ToArray();
        }

        if (clients.Length > 0)
        {
            try
            {
                await Task.WhenAll(clients).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
            }
            catch (AggregateException)
            {
            }
        }

        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            Task handler = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
            lock (_sync)
            {
                _clients.Add(handler);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            {
                FakeHttpRequest? request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                lock (_sync)
                {
                    _requestLog.Add(request.Method + " " + request.Target);
                }

                FakeHttpResponse response = Route(request);
                await WriteResponseAsync(stream, response, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidDataException ex)
        {
            ProbeLog.Debug("FakeServer", "Rejected malformed request: " + ex.Message);
        }
    }

    private static async Task<FakeHttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[8192];
        using MemoryStream headerBuffer = new();
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            headerBuffer.Write(buffer, 0, read);
            if (headerBuffer.Length > MaxHeaderBytes)
            {
                throw new InvalidDataException("Request headers exceed the configured limit.");
            }

            headerEnd = FindHeaderEnd(headerBuffer.GetBuffer(), (int)headerBuffer.Length);
        }

        byte[] received = headerBuffer.ToArray();
        string headerText = Encoding.ASCII.GetString(received, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }

        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2)
        {
            return null;
        }

        string method = requestLine[0].Trim().ToUpperInvariant();
        string target = requestLine[1].Trim();

        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            int colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                continue;
            }

            string name = line[..colonIndex].Trim();
            string value = line[(colonIndex + 1)..].Trim();
            headers[name] = value;
        }

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? lengthText))
        {
            _ = int.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength);
        }

        if (contentLength < 0 || contentLength > MaxBodyBytes)
        {
            throw new InvalidDataException("Request body exceeds the configured limit.");
        }

        byte[] body = new byte[contentLength];
        int alreadyRead = received.Length - (headerEnd + 4);
        int copied = Math.Clamp(alreadyRead, 0, contentLength);
        if (copied > 0)
        {
            Array.Copy(received, headerEnd + 4, body, 0, copied);
        }

        int offset = copied;
        while (offset < contentLength)
        {
            int read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        ParsePathAndQuery(target, out string path, out Dictionary<string, string> query);
        return new FakeHttpRequest(method, target, path, query, headers, body);
    }

    private static int FindHeaderEnd(byte[] bytes, int length)
    {
        for (int i = 0; i + 3 < length; i++)
        {
            if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static void ParsePathAndQuery(string target, out string path, out Dictionary<string, string> query)
    {
        string working = target;
        int schemeIndex = working.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            int slash = working.IndexOf('/', schemeIndex + 3);
            working = slash >= 0 ? working[slash..] : "/";
        }

        int queryIndex = working.IndexOf('?');
        string queryText = string.Empty;
        if (queryIndex >= 0)
        {
            queryText = working[(queryIndex + 1)..];
            working = working[..queryIndex];
        }

        int hashIndex = working.IndexOf('#');
        if (hashIndex >= 0)
        {
            working = working[..hashIndex];
        }

        path = working.Length == 0 ? "/" : working;
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in queryText.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equalsIndex = part.IndexOf('=');
            string rawName = equalsIndex >= 0 ? part[..equalsIndex] : part;
            string rawValue = equalsIndex >= 0 ? part[(equalsIndex + 1)..] : string.Empty;
            string name = DecodeComponent(rawName.Replace('+', ' '));
            string value = DecodeComponent(rawValue.Replace('+', ' '));
            if (name.Length > 0)
            {
                query[name] = value;
            }
        }
    }

    private static async Task WriteResponseAsync(NetworkStream stream, FakeHttpResponse response, CancellationToken cancellationToken)
    {
        StringBuilder head = new();
        head.Append("HTTP/1.1 ").Append(response.Status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(response.Reason).Append("\r\n");
        foreach (KeyValuePair<string, string> header in response.Headers)
        {
            head.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        head.Append("Content-Length: ").Append(response.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        head.Append("Connection: close\r\n\r\n");
        byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
        await stream.WriteAsync(headBytes, cancellationToken).ConfigureAwait(false);
        if (response.Body.Length > 0)
        {
            await stream.WriteAsync(response.Body, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private FakeHttpResponse Route(FakeHttpRequest request)
    {
        string method = request.Method;
        string path = request.Path;

        if (method == "GET" && path == "/login")
        {
            return Html(FakeMail.LoginPageHtml);
        }

        if (method == "GET" && path == "/app")
        {
            return Html(FakeMail.AppPageHtml);
        }

        if (method == "GET" && path == "/landing")
        {
            return Html(FakeMail.PublicLandingPageHtml);
        }

        if (method == "POST" && path == "/api/login")
        {
            return HandleLogin(request);
        }

        if (method == "GET" && path == "/api/challenge")
        {
            if (!IsAuthenticated(request))
            {
                return Unauthorized();
            }

            return Json(200, new { challengeId = FakeMail.ChallengeId, prompt = "Enter the 6-digit verification code." });
        }

        if (method == "POST" && path == "/api/challenge/verify")
        {
            return HandleChallengeVerify(request);
        }

        if (method == "GET" && path == "/api/folders")
        {
            if (request.Query.TryGetValue("simulate", out string? simulate) && simulate == "401")
            {
                return Json(401, new { error = "session_expired" });
            }

            if (!IsAuthenticated(request))
            {
                return Unauthorized();
            }

            return Json(200, FakeMail.Folders);
        }

        if (method == "GET" && path == "/api/messages")
        {
            return HandleMessages(request);
        }

        if (method == "POST" && path == "/api/send")
        {
            return HandleSend(request);
        }

        if (method == "GET" && path.StartsWith("/api/message/", StringComparison.Ordinal))
        {
            return HandleMessageGet(request);
        }

        return Json(404, new { error = "not_found" });
    }

    private FakeHttpResponse HandleLogin(FakeHttpRequest request)
    {
        if (!TryParseJsonBody(request.Body, out JsonDocument? document) || document is null)
        {
            return Json(400, new { error = "invalid_request" });
        }

        using (document)
        {
            string email = GetStringProperty(document.RootElement, "email");
            string password = GetStringProperty(document.RootElement, "password");
            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@', StringComparison.Ordinal) || password.Length == 0)
            {
                return Json(401, new { error = "invalid_credentials" });
            }
        }

        FakeHttpResponse response = Json(200, new
        {
            token = FakeMail.TokenJwt,
            tokenType = "Bearer",
            expiresIn = 3600,
        });
        List<KeyValuePair<string, string>> headers = [.. response.Headers];
        headers.Add(new KeyValuePair<string, string>(
            "Set-Cookie",
            FakeMail.SessionCookieName + "=" + FakeMail.SessionCookieValue + "; Path=/; HttpOnly; SameSite=Lax; Max-Age=3600"));
        return new FakeHttpResponse(response.Status, response.Reason, headers, response.Body);
    }

    private FakeHttpResponse HandleChallengeVerify(FakeHttpRequest request)
    {
        if (!IsAuthenticated(request))
        {
            return Unauthorized();
        }

        if (!TryParseJsonBody(request.Body, out JsonDocument? document) || document is null)
        {
            return Json(400, new { error = "invalid_request" });
        }

        using (document)
        {
            string code = GetStringProperty(document.RootElement, "code");
            if (code != FakeMail.ChallengeCode)
            {
                return Json(403, new { error = "invalid_challenge" });
            }
        }

        return Json(200, new { ok = true });
    }

    private FakeHttpResponse HandleMessages(FakeHttpRequest request)
    {
        if (!IsAuthenticated(request))
        {
            return Unauthorized();
        }

        string folder = request.Query.TryGetValue("folder", out string? requestedFolder) && requestedFolder.Length > 0
            ? requestedFolder
            : "INBOX";
        DateTimeOffset? since = null;
        if (request.Query.TryGetValue("since", out string? sinceText) && sinceText.Length > 0)
        {
            if (!DateTimeOffset.TryParse(
                    sinceText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset parsedSince))
            {
                return Json(400, new { error = "invalid_since" });
            }

            since = parsedSince;
        }

        return Json(200, FakeMail.GetMessages(folder, since));
    }

    private FakeHttpResponse HandleMessageGet(FakeHttpRequest request)
    {
        if (!IsAuthenticated(request))
        {
            return Unauthorized();
        }

        string[] segments = request.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 || !int.TryParse(segments[2], NumberStyles.None, CultureInfo.InvariantCulture, out int id) || !FakeMail.IsKnownMessage(id))
        {
            return Json(404, new { error = "message_not_found" });
        }

        if (segments.Length == 3)
        {
            FakeMessageDetail? detail = FakeMail.GetMessageDetail(id);
            return detail is null ? Json(404, new { error = "message_not_found" }) : Json(200, detail);
        }

        if (segments.Length == 4 && segments[3] == "raw")
        {
            string? raw = FakeMail.GetRawMessage(id);
            if (raw is null)
            {
                return Json(404, new { error = "message_not_found" });
            }

            return File(200, "message/rfc822", "message-" + id.ToString(CultureInfo.InvariantCulture) + ".eml", Encoding.UTF8.GetBytes(raw));
        }

        if (segments.Length == 5
            && segments[3] == "attachment"
            && int.TryParse(segments[4], NumberStyles.None, CultureInfo.InvariantCulture, out int attachmentIndex))
        {
            byte[]? bytes = FakeMail.GetAttachment(id, attachmentIndex);
            string? fileName = FakeMail.GetAttachmentFileName(id, attachmentIndex);
            if (bytes is null || fileName is null)
            {
                return Json(404, new { error = "attachment_not_found" });
            }

            return File(200, "application/octet-stream", fileName, bytes);
        }

        return Json(404, new { error = "not_found" });
    }

    private FakeHttpResponse HandleSend(FakeHttpRequest request)
    {
        if (!IsAuthenticated(request))
        {
            return Unauthorized();
        }

        if (!TryParseJsonBody(request.Body, out JsonDocument? document) || document is null)
        {
            return Json(400, new { error = "invalid_request" });
        }

        using (document)
        {
            string to = GetStringProperty(document.RootElement, "to");
            if (string.IsNullOrWhiteSpace(to) || !to.Contains('@', StringComparison.Ordinal))
            {
                return Json(400, new { error = "invalid_message" });
            }
        }

        return Json(200, new { messageId = "3001", status = "queued" });
    }

    private static bool IsAuthenticated(FakeHttpRequest request)
    {
        if (request.Headers.TryGetValue("Authorization", out string? authorization)
            && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            string token = authorization["Bearer ".Length..].Trim();
            if (string.Equals(token, FakeMail.TokenJwt, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (request.Headers.TryGetValue("Cookie", out string? cookie))
        {
            foreach (string part in cookie.Split(';'))
            {
                int equalsIndex = part.IndexOf('=');
                if (equalsIndex <= 0)
                {
                    continue;
                }

                string name = part[..equalsIndex].Trim();
                string value = part[(equalsIndex + 1)..].Trim();
                if (name == FakeMail.SessionCookieName && value == FakeMail.SessionCookieValue)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryParseJsonBody(byte[] body, out JsonDocument? document)
    {
        document = null;
        if (body.Length == 0)
        {
            return false;
        }

        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string GetStringProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    private static FakeHttpResponse Html(string html) => new(
        200,
        "OK",
        [
            new KeyValuePair<string, string>("Content-Type", "text/html; charset=utf-8"),
            new KeyValuePair<string, string>("Cache-Control", "no-store"),
        ],
        Encoding.UTF8.GetBytes(html));

    private static FakeHttpResponse Json(int status, object payload) => new(
        status,
        ReasonFor(status),
        [
            new KeyValuePair<string, string>("Content-Type", "application/json; charset=utf-8"),
            new KeyValuePair<string, string>("Cache-Control", "no-store"),
        ],
        JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType(), _jsonOptions));

    private static FakeHttpResponse File(int status, string contentType, string fileName, byte[] body) => new(
        status,
        ReasonFor(status),
        [
            new KeyValuePair<string, string>("Content-Type", contentType),
            new KeyValuePair<string, string>("Content-Disposition", "attachment; filename=\"" + fileName + "\""),
            new KeyValuePair<string, string>("Cache-Control", "no-store"),
        ],
        body);

    private static FakeHttpResponse Unauthorized() => Json(401, new { error = "unauthorized" });

    private static string ReasonFor(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        _ => "Status",
    };

    private static string DecodeComponent(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
