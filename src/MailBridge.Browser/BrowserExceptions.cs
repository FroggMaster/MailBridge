namespace MailBridge.Browser;

/// <summary>
/// Raised when a browser session cannot be provided without the operator, either because a login failed,
/// a second factor or challenge must be completed, or the provider ended the session.
/// </summary>
public sealed class BrowserAuthenticationRequiredException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="BrowserAuthenticationRequiredException"/> class.</summary>
    /// <param name="state">The authentication state that requires the operator.</param>
    /// <param name="reason">Why the operator is needed.</param>
    /// <param name="innerException">The underlying exception, when there is one.</param>
    public BrowserAuthenticationRequiredException(LoginState state, string? reason, Exception? innerException = null)
        : base(string.IsNullOrWhiteSpace(reason) ? "Browser authentication requires the operator." : reason, innerException)
    {
        State = state;
        Reason = reason;
    }

    /// <summary>Gets the authentication state that requires the operator.</summary>
    public LoginState State { get; }

    /// <summary>Gets the reason the operator is needed, when one is known.</summary>
    public string? Reason { get; }
}

/// <summary>Raised when the browser engine cannot be launched or the provider login page cannot be opened.</summary>
public sealed class BrowserUnavailableException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="BrowserUnavailableException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    /// <param name="innerException">The underlying exception, when there is one.</param>
    public BrowserUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
