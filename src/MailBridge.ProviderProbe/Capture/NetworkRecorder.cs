using System.Text;
using MailBridge.ProviderProbe.Logging;
using MailBridge.ProviderProbe.Model;
using Microsoft.Playwright;

namespace MailBridge.ProviderProbe.Capture;

/// <summary>
/// Subscribes to Playwright request and response events on a browser context and records every exchange,
/// including request headers and post data and response headers and bodies where available. Bodies larger
/// than the configured limits are skipped and the reason is recorded.
/// </summary>
internal sealed class NetworkRecorder
{
    public const int DefaultMaxTextBodyBytes = 512 * 1024;
    public const int DefaultMaxBinaryBodyBytes = 2 * 1024 * 1024;

    private readonly object _sync = new();
    private readonly List<ExchangeBuilder> _exchanges = [];
    private readonly Dictionary<IRequest, ExchangeBuilder> _byRequest = new(ReferenceEqualityComparer.Instance);
    private readonly List<Task> _pendingTasks = [];
    private readonly int _maxTextBodyBytes;
    private readonly int _maxBinaryBodyBytes;
    private int _nextSequence;

    public NetworkRecorder(
        int maxTextBodyBytes = DefaultMaxTextBodyBytes,
        int maxBinaryBodyBytes = DefaultMaxBinaryBodyBytes)
    {
        _maxTextBodyBytes = maxTextBodyBytes;
        _maxBinaryBodyBytes = maxBinaryBodyBytes;
    }

    /// <summary>
    /// Attaches event handlers to the given context so every request and response from every page in the
    /// context is captured.
    /// </summary>
    public void Attach(IBrowserContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Request += OnRequest;
        context.Response += OnResponse;
        context.RequestFinished += OnRequestFinished;
        context.RequestFailed += OnRequestFailed;
    }

    /// <summary>
    /// Waits for all in-flight header and body reads and returns an ordered snapshot of every recorded
    /// exchange.
    /// </summary>
    public async Task<IReadOnlyList<CapturedExchange>> DrainAsync(CancellationToken cancellationToken = default)
    {
        for (int pass = 0; pass < 5; pass++)
        {
            Task[] tasks;
            lock (_sync)
            {
                tasks = _pendingTasks.ToArray();
            }

            if (tasks.Length > 0)
            {
                foreach (Task task in tasks)
                {
                    try
                    {
                        await task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (TimeoutException)
                    {
                        ProbeLog.Warn("Capture", "A pending header or body read did not finish within 15 seconds; continuing with the data captured so far.");
                    }
                    catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException or InvalidOperationException)
                    {
                        ProbeLog.Debug("Capture", "Pending capture task did not complete cleanly: " + ex.Message);
                    }
                }
            }

            try
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }

            bool more;
            lock (_sync)
            {
                more = _pendingTasks.Count > tasks.Length;
            }

            if (!more)
            {
                break;
            }
        }

        lock (_sync)
        {
            return BuildSnapshots();
        }
    }

    private void OnRequest(object? sender, IRequest request)
    {
        try
        {
            ExchangeBuilder builder;
            lock (_sync)
            {
                if (_byRequest.ContainsKey(request))
                {
                    return;
                }

                builder = new ExchangeBuilder(_nextSequence++, DateTimeOffset.UtcNow)
                {
                    Method = request.Method ?? string.Empty,
                    Url = request.Url ?? string.Empty,
                    ResourceType = request.ResourceType ?? string.Empty,
                    IsNavigationRequest = request.IsNavigationRequest,
                };
                _exchanges.Add(builder);
                _byRequest[request] = builder;
                _pendingTasks.Add(PopulateRequestAsync(builder, request));
            }
        }
        catch (PlaywrightException ex)
        {
            ProbeLog.Warn("Capture", "Failed to record request: " + ex.Message);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnResponse(object? sender, IResponse response)
    {
        try
        {
            IRequest request = response.Request;
            ExchangeBuilder builder;
            lock (_sync)
            {
                if (!_byRequest.TryGetValue(request, out ExchangeBuilder? existing))
                {
                    existing = new ExchangeBuilder(_nextSequence++, DateTimeOffset.UtcNow)
                    {
                        Method = request.Method ?? string.Empty,
                        Url = request.Url ?? string.Empty,
                        ResourceType = request.ResourceType ?? string.Empty,
                        IsNavigationRequest = request.IsNavigationRequest,
                    };
                    _exchanges.Add(existing);
                    _byRequest[request] = existing;
                    _pendingTasks.Add(PopulateRequestAsync(existing, request));
                }

                builder = existing;
                builder.Status = response.Status;
                builder.StatusText = response.StatusText ?? string.Empty;
                builder.ResponseSeenAtUtc = DateTimeOffset.UtcNow;
                _pendingTasks.Add(PopulateResponseAsync(builder, response));
            }
        }
        catch (PlaywrightException ex)
        {
            ProbeLog.Debug("Capture", "Failed to record response: " + ex.Message);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnRequestFinished(object? sender, IRequest request)
    {
        lock (_sync)
        {
            if (_byRequest.Remove(request, out ExchangeBuilder? builder))
            {
                builder.CompletedAtUtc = DateTimeOffset.UtcNow;
            }
        }
    }

    private void OnRequestFailed(object? sender, IRequest request)
    {
        try
        {
            lock (_sync)
            {
                if (_byRequest.Remove(request, out ExchangeBuilder? builder))
                {
                    builder.Failure = request.Failure ?? "request failed";
                    builder.CompletedAtUtc = DateTimeOffset.UtcNow;
                }
            }
        }
        catch (PlaywrightException ex)
        {
            ProbeLog.Debug("Capture", "Failed to record request failure: " + ex.Message);
        }
    }

    private async Task PopulateRequestAsync(ExchangeBuilder builder, IRequest request)
    {
        try
        {
            IReadOnlyList<Header> headers = await request.HeadersArrayAsync().ConfigureAwait(false);
            List<HeaderPair> pairs = new(headers.Count);
            string? contentType = null;
            foreach (Header header in headers)
            {
                pairs.Add(new HeaderPair(header.Name, header.Value));
                if (string.Equals(header.Name, "content-type", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = header.Value;
                }
            }

            string? postData = null;
            try
            {
                postData = request.PostData;
                if (postData is null)
                {
                    byte[]? buffer = request.PostDataBuffer;
                    if (buffer is not null && buffer.Length > 0)
                    {
                        postData = Encoding.UTF8.GetString(buffer);
                    }
                }
            }
            catch (PlaywrightException)
            {
            }

            lock (_sync)
            {
                builder.RequestHeaders = pairs;
                builder.PostData = postData;
                builder.PostDataContentType = contentType;
            }
        }
        catch (PlaywrightException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task PopulateResponseAsync(ExchangeBuilder builder, IResponse response)
    {
        try
        {
            IReadOnlyList<Header> headers = await response.HeadersArrayAsync().ConfigureAwait(false);
            List<HeaderPair> pairs = new(headers.Count);
            string? contentType = null;
            long contentLength = -1;
            foreach (Header header in headers)
            {
                pairs.Add(new HeaderPair(header.Name, header.Value));
                if (string.Equals(header.Name, "content-type", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = header.Value;
                }
                else if (string.Equals(header.Name, "content-length", StringComparison.OrdinalIgnoreCase))
                {
                    _ = long.TryParse(header.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out contentLength);
                }
            }

            int status = response.Status;
            byte[]? bodyBytes = null;
            long sizeBytes = contentLength >= 0 ? contentLength : 0;
            string? skipReason = null;

            if (status is 204 or 304 || (status >= 300 && status < 400))
            {
                skipReason = status is >= 300 and < 400 && status != 304 ? "redirect response has no body" : "response has no body";
                if (sizeBytes < 0)
                {
                    sizeBytes = 0;
                }
            }
            else
            {
                string url = response.Url ?? builder.Url;
                bool textLike = BodyClassifier.IsTextLikeContentType(contentType, url);
                long limit = textLike ? _maxTextBodyBytes : _maxBinaryBodyBytes;
                if (contentLength > limit)
                {
                    skipReason = "response exceeds capture limit of " + limit.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes";
                }
                else
                {
                    try
                    {
                        byte[] data = await response.BodyAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        sizeBytes = data.Length;
                        if (data.Length > limit)
                        {
                            skipReason = "response exceeds capture limit of " + limit.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes";
                        }
                        else
                        {
                            bodyBytes = data;
                        }
                    }
                    catch (TimeoutException)
                    {
                        skipReason = "body unavailable: read timed out after 10 seconds";
                    }
                    catch (PlaywrightException ex)
                    {
                        skipReason = "body unavailable: " + ex.Message;
                    }
                    catch (ObjectDisposedException)
                    {
                        skipReason = "body unavailable: response closed";
                    }
                }
            }

            lock (_sync)
            {
                builder.ResponseHeaders = pairs;
                builder.ResponseContentType = contentType;
                builder.ResponseSizeBytes = sizeBytes < 0 ? 0 : sizeBytes;
                builder.BodyBytes = bodyBytes;
                builder.BodySkipReason = skipReason;
            }
        }
        catch (PlaywrightException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private List<CapturedExchange> BuildSnapshots()
    {
        List<CapturedExchange> result = new(_exchanges.Count);
        foreach (ExchangeBuilder builder in _exchanges.OrderBy(static item => item.Sequence))
        {
            CapturedRequest request = new(
                builder.Method,
                builder.Url,
                builder.ResourceType ?? string.Empty,
                builder.IsNavigationRequest,
                builder.RequestHeaders ?? [],
                builder.PostData,
                builder.PostDataContentType);

            CapturedResponse? response = null;
            if (builder.Status is int status)
            {
                response = new CapturedResponse(
                    status,
                    builder.StatusText ?? string.Empty,
                    builder.ResponseContentType,
                    builder.ResponseHeaders ?? [],
                    builder.ResponseSizeBytes,
                    builder.BodyBytes,
                    builder.BodySkipReason);
            }

            DateTimeOffset end = builder.CompletedAtUtc ?? builder.ResponseSeenAtUtc ?? DateTimeOffset.UtcNow;
            double durationMs = Math.Max(0, (end - builder.StartedAtUtc).TotalMilliseconds);
            result.Add(new CapturedExchange(
                builder.Sequence,
                builder.StartedAtUtc,
                Math.Round(durationMs, 3),
                request,
                response,
                builder.Failure));
        }

        return result;
    }

    private sealed class ExchangeBuilder
    {
        public ExchangeBuilder(int sequence, DateTimeOffset startedAtUtc)
        {
            Sequence = sequence;
            StartedAtUtc = startedAtUtc;
        }

        public int Sequence { get; }

        public DateTimeOffset StartedAtUtc { get; }

        public string Method { get; init; } = string.Empty;

        public string Url { get; init; } = string.Empty;

        public string ResourceType { get; init; } = string.Empty;

        public bool IsNavigationRequest { get; init; }

        public IReadOnlyList<HeaderPair>? RequestHeaders { get; set; }

        public string? PostData { get; set; }

        public string? PostDataContentType { get; set; }

        public int? Status { get; set; }

        public string? StatusText { get; set; }

        public string? ResponseContentType { get; set; }

        public IReadOnlyList<HeaderPair>? ResponseHeaders { get; set; }

        public long ResponseSizeBytes { get; set; }

        public byte[]? BodyBytes { get; set; }

        public string? BodySkipReason { get; set; }

        public DateTimeOffset? ResponseSeenAtUtc { get; set; }

        public DateTimeOffset? CompletedAtUtc { get; set; }

        public string? Failure { get; set; }
    }
}
