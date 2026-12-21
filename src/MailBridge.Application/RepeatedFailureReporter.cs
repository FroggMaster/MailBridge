using System.Globalization;

namespace MailBridge.Application;

/// <summary>What a repeated failure report means for the caller.</summary>
public enum FailureReportKind
{
    /// <summary>The failure was not reported before, so it is logged as an error.</summary>
    First,

    /// <summary>The same failure was reported again after a pause, so it is logged as a warning.</summary>
    Repeat,

    /// <summary>The failure is unchanged and was reported recently, so it stays quiet.</summary>
    Silent,
}

/// <summary>
/// Keeps track of a failure that repeats, so a condition that waits for the operator is reported once
/// instead of on every pass. The first failure of a kind is reported, an unchanged failure stays quiet
/// until the repeat interval has passed and a failure that changed is reported again.
/// </summary>
public sealed class RepeatedFailureReporter
{
    /// <summary>The default time a repeated failure stays quiet.</summary>
    public static readonly TimeSpan DefaultRepeatInterval = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, FailureReport> _reports = [];
    private readonly TimeSpan _repeatInterval;

    /// <summary>Creates the reporter.</summary>
    /// <param name="repeatInterval">How long a repeated failure stays quiet.</param>
    public RepeatedFailureReporter(TimeSpan? repeatInterval = null)
    {
        _repeatInterval = repeatInterval ?? DefaultRepeatInterval;
    }

    /// <summary>Reports a failure and says whether it should be written to the log.</summary>
    /// <param name="accountId">The account the failure belongs to.</param>
    /// <param name="message">The message of the failure, used to recognise a repeat.</param>
    /// <param name="now">The current time.</param>
    /// <returns>What the caller should do with the failure.</returns>
    public FailureReportKind Report(Guid accountId, string message, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(message);

        lock (_gate)
        {
            if (_reports.TryGetValue(accountId, out FailureReport? report))
            {
                if (!string.Equals(report.Message, message, StringComparison.Ordinal))
                {
                    _reports[accountId] = new FailureReport(message, now);
                    return FailureReportKind.First;
                }

                if (now - report.ReportedUtc >= _repeatInterval)
                {
                    _reports[accountId] = new FailureReport(message, now);
                    return FailureReportKind.Repeat;
                }

                return FailureReportKind.Silent;
            }

            _reports[accountId] = new FailureReport(message, now);
            return FailureReportKind.First;
        }
    }

    /// <summary>Forgets the failure of an account and says whether there was one.</summary>
    /// <param name="accountId">The account that works again.</param>
    /// <returns>Whether a failure was remembered for the account.</returns>
    public bool Clear(Guid accountId)
    {
        lock (_gate)
        {
            return _reports.Remove(accountId);
        }
    }

    /// <summary>Forgets the failures of accounts that no longer exist.</summary>
    /// <param name="accountIds">The accounts that exist.</param>
    public void ForgetMissing(IReadOnlyCollection<Guid> accountIds)
    {
        ArgumentNullException.ThrowIfNull(accountIds);

        lock (_gate)
        {
            List<Guid> removed = _reports.Keys.Where(id => !accountIds.Contains(id)).ToList();
            foreach (Guid id in removed)
            {
                _reports.Remove(id);
            }
        }
    }

    /// <summary>How many accounts have a remembered failure.</summary>
    public int TrackedCount
    {
        get
        {
            lock (_gate)
            {
                return _reports.Count;
            }
        }
    }

    /// <summary>One remembered failure of one account.</summary>
    /// <param name="Message">The message of the failure.</param>
    /// <param name="ReportedUtc">When the failure was last reported.</param>
    private sealed record FailureReport(string Message, DateTimeOffset ReportedUtc);
}
