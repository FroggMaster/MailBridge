using System.Globalization;
using MailBridge.Core.Logging;

namespace MailBridge.Service;

/// <summary>
/// Passes an operator supplied second factor code from the management API to a sign-in that is waiting
/// for it. The browser layer asks for a code through <see cref="RequestCodeAsync"/> when a headless session
/// reaches a challenge page, and the operator answers with the code endpoint. The bridge only relays the
/// code; it never generates, guesses or stores one.
/// </summary>
public sealed class ChallengeCoordinator
{
    private static readonly TimeSpan CodeWaitTimeout = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, TaskCompletionSource<string?>> _pending = [];

    /// <summary>Waits for the operator to supply a code for an account.</summary>
    /// <param name="accountId">The account whose sign-in is waiting.</param>
    /// <param name="cancellationToken">Cancels the wait, for example when the service stops.</param>
    /// <returns>The code, or null when none arrived in time or the wait was cancelled by the sign-in.</returns>
    public async Task<string?> RequestCodeAsync(Guid accountId, CancellationToken cancellationToken)
    {
        TaskCompletionSource<string?> source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pending[accountId] = source;
        }

        try
        {
            return await source.Task.WaitAsync(CodeWaitTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            MailBridgeLog.Warn("Auth", "No second factor code was supplied within the wait time; the sign-in stops and waits for the operator.");
            return null;
        }
        finally
        {
            lock (_gate)
            {
                if (_pending.TryGetValue(accountId, out TaskCompletionSource<string?>? current) && ReferenceEquals(current, source))
                {
                    _pending.Remove(accountId);
                }
            }
        }
    }

    /// <summary>Delivers a code to the sign-in of an account that is waiting for one.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="code">The code the operator supplied.</param>
    /// <returns>True when a sign-in was waiting and received the code.</returns>
    public bool SupplyCode(Guid accountId, string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        TaskCompletionSource<string?>? source;
        lock (_gate)
        {
            _pending.TryGetValue(accountId, out source);
        }

        return source is not null && source.TrySetResult(code.Trim());
    }

    /// <summary>Reports whether a sign-in of an account is waiting for a code.</summary>
    /// <param name="accountId">The account.</param>
    /// <returns>True when a sign-in is waiting.</returns>
    public bool IsWaiting(Guid accountId)
    {
        lock (_gate)
        {
            return _pending.ContainsKey(accountId);
        }
    }

    /// <summary>Ends every pending wait, for example when the service stops.</summary>
    public void CancelAll()
    {
        List<TaskCompletionSource<string?>> sources;
        lock (_gate)
        {
            sources = [.. _pending.Values];
            _pending.Clear();
        }

        foreach (TaskCompletionSource<string?> source in sources)
        {
            source.TrySetResult(null);
        }
    }

    /// <summary>Describes how many sign-ins are waiting for a code, for logging.</summary>
    /// <returns>The count as text.</returns>
    public string DescribeWaiting()
    {
        lock (_gate)
        {
            return _pending.Count.ToString(CultureInfo.InvariantCulture);
        }
    }
}
