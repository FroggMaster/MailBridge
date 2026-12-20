using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;

namespace MailBridge.Providers.MailCom;

/// <summary>The kind of request being made against the provider's request budget.</summary>
public enum RequestKind
{
    /// <summary>An ordinary steady state request such as listing folders or messages.</summary>
    SteadyState,

    /// <summary>A backfill request such as fetching a message body or an attachment.</summary>
    Backfill,
}

/// <summary>The decision of the request budget for one request.</summary>
/// <param name="Allowed">Whether the request may be made now.</param>
/// <param name="Reason">Why the request was refused, when it was.</param>
/// <param name="RetryAfter">How long until the allowance that refused the request is expected to open.</param>
public sealed record RequestBudgetDecision(bool Allowed, string? Reason, TimeSpan? RetryAfter);

/// <summary>
/// The request budget of ADR-0010 and ADR-0011. It allows at most
/// <see cref="SynchronizationOptions.MaxRequestsPerMinute"/> requests in any rolling minute, waits a
/// randomised delay between requests, applies a separate hourly allowance to backfill requests, and
/// stops the account after <see cref="SynchronizationOptions.MaxConsecutiveFailures"/> consecutive
/// failures until an operator resumes it. Every request the transport makes passes through one shared
/// instance.
/// </summary>
public sealed class RequestBudget : IDisposable
{
    private readonly object _failureGate = new();
    private readonly object _randomGate = new();
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly Queue<DateTimeOffset> _minuteWindow = new();
    private readonly Queue<DateTimeOffset> _backfillWindow = new();
    private readonly TimeProvider _timeProvider;
    private readonly Random _random;
    private readonly int _maxRequestsPerMinute;
    private readonly int _maxBackfillRequestsPerHour;
    private readonly int _maxConsecutiveFailures;
    private readonly int _minDelayMilliseconds;
    private readonly int _maxDelayMilliseconds;
    private DateTimeOffset? _lastRequestUtc;
    private int _consecutiveFailures;
    private bool _stopped;
    private string? _stopReason;
    private DateTimeOffset? _stoppedAtUtc;
    private bool _disposed;

    /// <summary>Initializes a new request budget from the synchronisation options.</summary>
    /// <param name="options">The synchronisation options that configure the allowances and delays.</param>
    /// <param name="timeProvider">The time source, defaulting to the system clock.</param>
    /// <param name="random">The random source for the inter-request delay, defaulting to <see cref="Random.Shared"/>.</param>
    public RequestBudget(SynchronizationOptions options, TimeProvider? timeProvider = null, Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _maxRequestsPerMinute = Math.Max(1, options.MaxRequestsPerMinute);
        _maxBackfillRequestsPerHour = Math.Max(1, options.MaxBackfillRequestsPerHour);
        _maxConsecutiveFailures = Math.Max(1, options.MaxConsecutiveFailures);
        int minDelay = Math.Max(0, options.MinRequestDelayMilliseconds);
        int maxDelay = Math.Max(minDelay, options.MaxRequestDelayMilliseconds);
        _minDelayMilliseconds = minDelay;
        _maxDelayMilliseconds = maxDelay;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _random = random ?? Random.Shared;
    }

    /// <summary>Gets the rolling per minute request allowance.</summary>
    public int MaxRequestsPerMinute => _maxRequestsPerMinute;

    /// <summary>Gets the hourly allowance for backfill requests.</summary>
    public int MaxBackfillRequestsPerHour => _maxBackfillRequestsPerHour;

    /// <summary>Gets how many consecutive failures stop the account.</summary>
    public int MaxConsecutiveFailures => _maxConsecutiveFailures;

    /// <summary>Gets the current number of consecutive failures.</summary>
    public int ConsecutiveFailures
    {
        get
        {
            lock (_failureGate)
            {
                return _consecutiveFailures;
            }
        }
    }

    /// <summary>Gets whether the consecutive failure counter has stopped the account.</summary>
    public bool IsStopped
    {
        get
        {
            lock (_failureGate)
            {
                return _stopped;
            }
        }
    }

    /// <summary>Gets the reason the account was stopped, when it is stopped.</summary>
    public string? StopReason
    {
        get
        {
            lock (_failureGate)
            {
                return _stopReason;
            }
        }
    }

    /// <summary>Gets when the account was stopped, when it is stopped.</summary>
    public DateTimeOffset? StoppedAtUtc
    {
        get
        {
            lock (_failureGate)
            {
                return _stoppedAtUtc;
            }
        }
    }

    /// <summary>
    /// Requests permission to make one request, waiting the randomised inter-request delay when needed.
    /// The method returns a refusal instead of waiting for a rolling allowance to open, so the caller can
    /// reschedule the work.
    /// </summary>
    /// <param name="kind">Whether the request is steady state or part of a backfill.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The decision, with the reason and retry interval when the request is refused.</returns>
    public async Task<RequestBudgetDecision> TryAcquireAsync(RequestKind kind, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            Prune(now);

            RequestBudgetDecision? stopped = CheckStopped();
            if (stopped is not null)
            {
                return stopped;
            }

            RequestBudgetDecision? refusal = CheckAllowance(now, kind);
            if (refusal is not null)
            {
                return refusal;
            }

            TimeSpan delay = ComputeDelay(now);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
                now = _timeProvider.GetUtcNow();
                Prune(now);

                stopped = CheckStopped();
                if (stopped is not null)
                {
                    return stopped;
                }

                refusal = CheckAllowance(now, kind);
                if (refusal is not null)
                {
                    return refusal;
                }
            }

            now = _timeProvider.GetUtcNow();
            _minuteWindow.Enqueue(now);
            if (kind == RequestKind.Backfill)
            {
                _backfillWindow.Enqueue(now);
            }

            _lastRequestUtc = now;
            return new RequestBudgetDecision(true, null, null);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    /// <summary>Records a request that completed without a transport or provider failure.</summary>
    public void RecordSuccess()
    {
        lock (_failureGate)
        {
            if (!_stopped)
            {
                _consecutiveFailures = 0;
            }
        }
    }

    /// <summary>
    /// Records a failed request. When the consecutive failure count reaches
    /// <see cref="MaxConsecutiveFailures"/> the account is stopped until <see cref="Reset"/> is called.
    /// </summary>
    /// <param name="reason">A non-sensitive description of the failure.</param>
    public void RecordFailure(string reason)
    {
        bool stoppedNow = false;
        string stopReason = string.Empty;
        int count;
        lock (_failureGate)
        {
            if (_stopped)
            {
                return;
            }

            _consecutiveFailures++;
            count = _consecutiveFailures;
            if (count >= _maxConsecutiveFailures)
            {
                _stopped = true;
                _stoppedAtUtc = _timeProvider.GetUtcNow();
                _stopReason = string.IsNullOrWhiteSpace(reason) ? "consecutive request failures" : reason;
                stopReason = _stopReason;
                stoppedNow = true;
            }
        }

        if (stoppedNow)
        {
            MailBridgeLog.Warn(
                "MailCom",
                "The account is stopped after " + count.ToString(CultureInfo.InvariantCulture)
                + " consecutive failures. An operator must resume it before further requests are made.",
                new Dictionary<string, object?> { ["reason"] = stopReason });
        }
    }

    /// <summary>
    /// Resumes the account after an operator intervention, clearing the consecutive failure counter and the
    /// stop state. The rolling request windows are kept so resuming cannot burst past the allowances.
    /// </summary>
    /// <param name="reason">An optional non-sensitive note describing why the account is being resumed.</param>
    public void Reset(string? reason = null)
    {
        lock (_failureGate)
        {
            _consecutiveFailures = 0;
            _stopped = false;
            _stopReason = null;
            _stoppedAtUtc = null;
        }

        MailBridgeLog.Info(
            "MailCom",
            "The request budget was resumed by the operator.",
            string.IsNullOrWhiteSpace(reason) ? null : new Dictionary<string, object?> { ["reason"] = reason });
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _requestGate.Dispose();
    }

    private RequestBudgetDecision? CheckStopped()
    {
        lock (_failureGate)
        {
            if (_stopped)
            {
                return new RequestBudgetDecision(
                    false,
                    "the account is stopped after " + _maxConsecutiveFailures.ToString(CultureInfo.InvariantCulture)
                    + " consecutive failures until an operator resumes it",
                    null);
            }

            return null;
        }
    }

    private RequestBudgetDecision? CheckAllowance(DateTimeOffset now, RequestKind kind)
    {
        if (_minuteWindow.Count >= _maxRequestsPerMinute)
        {
            DateTimeOffset oldest = _minuteWindow.Peek();
            TimeSpan retry = oldest.AddMinutes(1) - now;
            if (retry < TimeSpan.Zero)
            {
                retry = TimeSpan.Zero;
            }

            return new RequestBudgetDecision(
                false,
                "the per minute allowance of " + _maxRequestsPerMinute.ToString(CultureInfo.InvariantCulture)
                + " requests is exhausted",
                retry);
        }

        if (kind == RequestKind.Backfill && _backfillWindow.Count >= _maxBackfillRequestsPerHour)
        {
            DateTimeOffset oldest = _backfillWindow.Peek();
            TimeSpan retry = oldest.AddHours(1) - now;
            if (retry < TimeSpan.Zero)
            {
                retry = TimeSpan.Zero;
            }

            return new RequestBudgetDecision(
                false,
                "the backfill hourly allowance of " + _maxBackfillRequestsPerHour.ToString(CultureInfo.InvariantCulture)
                + " requests is exhausted",
                retry);
        }

        return null;
    }

    private void Prune(DateTimeOffset now)
    {
        DateTimeOffset minuteCutoff = now.AddMinutes(-1);
        while (_minuteWindow.Count > 0 && _minuteWindow.Peek() <= minuteCutoff)
        {
            _minuteWindow.Dequeue();
        }

        DateTimeOffset hourCutoff = now.AddHours(-1);
        while (_backfillWindow.Count > 0 && _backfillWindow.Peek() <= hourCutoff)
        {
            _backfillWindow.Dequeue();
        }
    }

    [SuppressMessage(
        "Security",
        "CA5394:Do not use insecure randomness",
        Justification = "The randomised delay paces requests to the provider; it is not a security decision.")]
    private TimeSpan ComputeDelay(DateTimeOffset now)
    {
        if (_lastRequestUtc is null)
        {
            return TimeSpan.Zero;
        }

        int delayMilliseconds;
        lock (_randomGate)
        {
            if (_minDelayMilliseconds >= _maxDelayMilliseconds)
            {
                delayMilliseconds = _minDelayMilliseconds;
            }
            else
            {
                int upperBound = _maxDelayMilliseconds == int.MaxValue ? int.MaxValue : _maxDelayMilliseconds + 1;
                delayMilliseconds = _random.Next(_minDelayMilliseconds, upperBound);
            }
        }

        DateTimeOffset nextAllowed = _lastRequestUtc.Value.AddMilliseconds(delayMilliseconds);
        TimeSpan remaining = nextAllowed - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}
