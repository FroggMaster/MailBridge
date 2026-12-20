namespace MailBridge.Storage;

/// <summary>Raised when a metadata store or payload store operation fails for an expected reason.</summary>
public sealed class MailStoreException : Exception
{
    /// <summary>Initializes a new instance with the given error message.</summary>
    /// <param name="message">The message, which names the operation that failed.</param>
    public MailStoreException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance with the given error message and inner exception.</summary>
    /// <param name="message">The message, which names the operation that failed.</param>
    /// <param name="innerException">The underlying database or storage error.</param>
    public MailStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
