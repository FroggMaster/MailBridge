using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MailBridge.Core.Abstractions;

namespace MailBridge.Storage;

/// <summary>
/// The content addressed payload store. A payload is stored once per account under
/// <c>&lt;root&gt;/&lt;accountId&gt;/&lt;hash[0..1]&gt;/&lt;hash[2..3]&gt;/&lt;hash&gt;.eml</c>, where <c>hash</c>
/// is the lowercase hexadecimal SHA-256 of the exact stored bytes.
/// </summary>
public sealed class BlobStore : IBlobStore
{
    private const int HashLength = 64;
    private const int CopyBufferSize = 81920;
    private const int UnixReadOnly = 0;

    private readonly string _rootDirectory;

    /// <summary>Initializes a payload store rooted at the given directory.</summary>
    /// <param name="rootDirectory">The directory the payload files live under.</param>
    public BlobStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
    }

    /// <summary>The absolute root directory of the payload store.</summary>
    public string RootDirectory => _rootDirectory;

    /// <summary>
    /// Stores the payload under its content hash and returns the hash. If the file already exists the write is
    /// skipped, because the path is derived from the content and the write is idempotent.
    /// </summary>
    /// <param name="accountId">The account that owns the payload.</param>
    /// <param name="content">The payload bytes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The lowercase hexadecimal SHA-256 of the payload.</returns>
    public Task<string> WriteAsync(Guid accountId, byte[] content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        return WriteCoreAsync(accountId, content, cancellationToken);
    }

    private async Task<string> WriteCoreAsync(Guid accountId, byte[] payload, CancellationToken cancellationToken)
    {
        string hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        string finalPath = ResolvePath(accountId, hash);
        if (File.Exists(finalPath))
        {
            return hash;
        }

        string? directory = Path.GetDirectoryName(finalPath);
        if (directory is null)
        {
            throw new MailStoreException("BlobStore.WriteAsync: could not determine the payload directory.");
        }

        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(
            directory,
            hash + ".eml." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp");

        try
        {
            await using (FileStream stream = new(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, finalPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                FlushDirectoryEntry(directory);
            }
        }
        catch
        {
            TryDeleteFile(temporaryPath);
            throw;
        }

        return hash;
    }

    /// <summary>Opens a read only stream over a stored payload.</summary>
    /// <param name="accountId">The account that owns the payload.</param>
    /// <param name="contentHash">The lowercase hexadecimal SHA-256 of the payload.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A read only stream over the stored bytes.</returns>
    public Task<Stream> OpenReadAsync(Guid accountId, string contentHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = ResolvePath(accountId, contentHash);
        if (!File.Exists(path))
        {
            throw new MailStoreException(
                "BlobStore.OpenReadAsync: content '" + contentHash + "' for account '"
                + accountId.ToString("D", CultureInfo.InvariantCulture) + "' was not found.");
        }

        Stream stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult(stream);
    }

    /// <summary>Reports whether a payload is stored.</summary>
    /// <param name="accountId">The account that owns the payload.</param>
    /// <param name="contentHash">The lowercase hexadecimal SHA-256 of the payload.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Whether the payload file exists.</returns>
    public Task<bool> ExistsAsync(Guid accountId, string contentHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = ResolvePath(accountId, contentHash);
        return Task.FromResult(File.Exists(path));
    }

    /// <summary>Removes a stored payload. Removing a payload that is not stored does nothing.</summary>
    /// <param name="accountId">The account that owns the payload.</param>
    /// <param name="contentHash">The lowercase hexadecimal SHA-256 of the payload.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the payload has been removed.</returns>
    public Task DeleteAsync(Guid accountId, string contentHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = ResolvePath(accountId, contentHash);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    /// <summary>Checks that a value is a lowercase hexadecimal SHA-256 hash.</summary>
    /// <param name="contentHash">The candidate hash.</param>
    /// <returns>Whether the value is a valid lowercase SHA-256 hash.</returns>
    internal static bool IsValidHash([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? contentHash)
    {
        if (contentHash is null || contentHash.Length != HashLength)
        {
            return false;
        }

        foreach (char character in contentHash)
        {
            bool isHex = character is (>= '0' and <= '9') or (>= 'a' and <= 'f');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Builds the account relative payload path from an account id and a valid hash.</summary>
    /// <param name="accountId">The account that owns the payload.</param>
    /// <param name="contentHash">A valid lowercase SHA-256 hash.</param>
    /// <returns>The account relative path using forward slashes.</returns>
    internal static string GetRelativePath(Guid accountId, string contentHash)
    {
        return accountId.ToString("D", CultureInfo.InvariantCulture)
            + "/" + contentHash[..2] + "/" + contentHash[2..4] + "/" + contentHash + ".eml";
    }

    private string ResolvePath(Guid accountId, string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        if (!IsValidHash(contentHash))
        {
            throw new MailStoreException("BlobStore: content hash '" + contentHash + "' is not a lowercase SHA-256 hex string.");
        }

        string relative = GetRelativePath(accountId, contentHash).Replace('/', Path.DirectorySeparatorChar);
        string path = Path.GetFullPath(Path.Combine(_rootDirectory, relative));
        string rootPrefix = _rootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _rootDirectory
            : _rootDirectory + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(rootPrefix, comparison))
        {
            throw new MailStoreException("BlobStore: resolved path '" + path + "' escapes the payload root.");
        }

        return path;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // The temporary file is swept later; the original failure is more important.
        }
        catch (UnauthorizedAccessException)
        {
            // The temporary file is swept later; the original failure is more important.
        }
    }

    private static void FlushDirectoryEntry(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        int handle = UnixOpen(directory, UnixReadOnly);
        if (handle < 0)
        {
            return;
        }

        try
        {
            _ = UnixFsync(handle);
        }
        finally
        {
            _ = UnixClose(handle);
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int UnixOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int UnixFsync(int fileDescriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int UnixClose(int fileDescriptor);
}
