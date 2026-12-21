namespace MailBridge.Sync;

/// <summary>
/// The stable names of the failures that can repeat, so a caller can recognise that the same cause
/// stopped the pass again instead of a different problem.
/// </summary>
public static class SyncFailureKeys
{
    /// <summary>The provider needs a person, for example because the session ended.</summary>
    public const string NeedsOperator = "needs-operator";
}
