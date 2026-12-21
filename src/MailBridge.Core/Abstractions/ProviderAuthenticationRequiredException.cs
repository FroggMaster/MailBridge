namespace MailBridge.Core.Abstractions;

/// <summary>
/// Raised by a provider when the account needs a person, for example because the provider session ended
/// and the bridge must not sign in again on its own. The synchronisation stops and reports the failure
/// instead of retrying, and the account waits for an operator initiated sign-in.
/// </summary>
public class ProviderAuthenticationRequiredException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ProviderAuthenticationRequiredException"/> class.</summary>
    public ProviderAuthenticationRequiredException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ProviderAuthenticationRequiredException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    public ProviderAuthenticationRequiredException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ProviderAuthenticationRequiredException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    /// <param name="innerException">The underlying exception, when there is one.</param>
    public ProviderAuthenticationRequiredException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
