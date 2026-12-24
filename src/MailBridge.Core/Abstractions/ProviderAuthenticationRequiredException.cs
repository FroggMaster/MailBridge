namespace MailBridge.Core.Abstractions;

/// <summary>
/// Raised by a provider when an operation cannot continue with the current authentication session.
/// The provider adapter may first reset an expired session so the next scheduled pass can establish a
/// replacement session; failed credentials, challenges, and other operator-required conditions remain
/// stopped until an operator authenticates.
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
