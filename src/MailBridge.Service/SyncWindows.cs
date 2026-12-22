using MailBridge.Core.Configuration;

namespace MailBridge.Service;

/// <summary>
/// Remembers, per account, where the running synchronisation window starts. The window starts at the
/// configured initial date and stays there until a pass has completed or paused without a budget stop, so a
/// pass that stopped because the request budget ran out resumes the same window instead of skipping the
/// mail it has not reached yet. The overlap absorbs small differences between the provider's message dates
/// and the local clock; messages already stored are skipped cheaply.
/// </summary>
public sealed class SyncWindows
{
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, DateTimeOffset> _since = [];

    /// <summary>Returns the start of the window for the next pass of an account.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="options">The synchronisation options, for the initial window.</param>
    /// <returns>The oldest message date the next pass covers.</returns>
    public DateTimeOffset SinceFor(Guid accountId, SynchronizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        lock (_gate)
        {
            if (_since.TryGetValue(accountId, out DateTimeOffset existing))
            {
                return existing;
            }

            DateTimeOffset initial = options.InitialWindowDays > 0
                ? DateTimeOffset.UtcNow.AddDays(-options.InitialWindowDays)
                : DateTimeOffset.MinValue.AddDays(1);
            _since[accountId] = initial;
            return initial;
        }
    }

    /// <summary>Sets the window for the next pass after a pass that reached the end of the current window.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="passStartedUtc">When the completed pass started.</param>
    public void Advance(Guid accountId, DateTimeOffset passStartedUtc)
    {
        lock (_gate)
        {
            DateTimeOffset next = passStartedUtc - Overlap;
            if (_since.TryGetValue(accountId, out DateTimeOffset current) && next < current)
            {
                return;
            }

            _since[accountId] = next;
        }
    }

    /// <summary>Forgets the window of an account, so the next pass starts from the initial window again.</summary>
    /// <param name="accountId">The account.</param>
    public void Reset(Guid accountId)
    {
        lock (_gate)
        {
            _since.Remove(accountId);
        }
    }
}
