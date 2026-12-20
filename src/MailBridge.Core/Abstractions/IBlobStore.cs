namespace MailBridge.Core.Abstractions;

/// <summary>The content addressed store for the stored message bytes.</summary>
/// <remarks>
/// The path of a payload is derived from the account and the SHA-256 of its content, so a write is
/// idempotent and two messages with identical content share one file inside the same account.
/// </remarks>
public interface IBlobStore
{
    /// <summary>Stores the content and returns its hash.</summary>
    /// <param name="accountId">The account the payload belongs to.</param>
    /// <param name="content">The bytes to store.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The lowercase hex SHA-256 of the content.</returns>
    Task<string> WriteAsync(Guid accountId, byte[] content, CancellationToken cancellationToken);

    /// <summary>Opens the stored content for reading.</summary>
    /// <param name="accountId">The account the payload belongs to.</param>
    /// <param name="contentHash">The hash of the payload.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A read only stream over the stored bytes.</returns>
    Task<Stream> OpenReadAsync(Guid accountId, string contentHash, CancellationToken cancellationToken);

    /// <summary>Reports whether a payload is stored.</summary>
    Task<bool> ExistsAsync(Guid accountId, string contentHash, CancellationToken cancellationToken);

    /// <summary>Removes a stored payload.</summary>
    Task DeleteAsync(Guid accountId, string contentHash, CancellationToken cancellationToken);
}
