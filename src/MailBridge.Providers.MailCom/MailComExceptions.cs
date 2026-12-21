namespace MailBridge.Providers.MailCom;

using MailBridge.Core.Abstractions;

/// <summary>
/// Raised when the mail.com session is missing, expired or rejected by the provider, so an operator must
/// authenticate before the operation can be retried. No automatic re-login is attempted.
/// </summary>
public sealed class MailComAuthenticationRequiredException : ProviderAuthenticationRequiredException
{
    /// <summary>Initializes a new instance of the <see cref="MailComAuthenticationRequiredException"/> class.</summary>
    public MailComAuthenticationRequiredException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MailComAuthenticationRequiredException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    public MailComAuthenticationRequiredException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MailComAuthenticationRequiredException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    /// <param name="innerException">The underlying exception, when there is one.</param>
    public MailComAuthenticationRequiredException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Raised when a mail.com request may succeed later, for example after a backoff or the budget window.</summary>
public sealed class MailComTemporaryException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="MailComTemporaryException"/> class.</summary>
    public MailComTemporaryException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MailComTemporaryException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    public MailComTemporaryException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MailComTemporaryException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    /// <param name="innerException">The underlying exception, when there is one.</param>
    public MailComTemporaryException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when the provider's response does not have the shape this adapter understands, or a required
/// field is missing. It is reported rather than turned into an empty folder or an empty message list.
/// </summary>
public sealed class MailComProviderChangedException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="MailComProviderChangedException"/> class.</summary>
    public MailComProviderChangedException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MailComProviderChangedException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    public MailComProviderChangedException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MailComProviderChangedException"/> class.</summary>
    /// <param name="message">The failure description.</param>
    /// <param name="innerException">The underlying exception, when there is one.</param>
    public MailComProviderChangedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
