namespace MailBridge.Core.Abstractions;

/// <summary>
/// Raised by a provider transport when its request budget refuses a request because the rolling allowance
/// for the current minute or hour is exhausted. It is not a failure: the work is resumed on a later
/// synchronisation pass, so the engine treats it as a paced pause and the account stays healthy.
/// </summary>
public sealed class ProviderThrottledException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ProviderThrottledException"/> class.</summary>
    /// <param name="message">A description of which request was deferred and why.</param>
    /// <param name="retryAfter">How long until the allowance is expected to open, when the budget knows.</param>
    public ProviderThrottledException(string message, TimeSpan? retryAfter = null)
        : base(message)
    {
        RetryAfter = retryAfter;
    }

    /// <summary>How long until the allowance is expected to open, when the budget knows.</summary>
    public TimeSpan? RetryAfter { get; }
}
