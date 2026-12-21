using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MailBridge.Storage;

/// <summary>
/// Encrypts per-account environment values at rest with a per-instance AES-256-GCM key. The key lives in
/// <c>&lt;database directory&gt;/secrets/account-secrets.key</c> with owner-only permissions on Unix.
/// The key is excluded from backup archives unless the operator explicitly opts in to including it.
/// </summary>
internal sealed class AccountSecretProtector
{
    internal const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const string CipherPrefix = "v1:";

    private readonly object _gate = new();
    private readonly string _keyFilePath;
    private byte[]? _key;

    internal AccountSecretProtector(string keyFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyFilePath);
        _keyFilePath = Path.GetFullPath(keyFilePath);
    }

    /// <summary>
    /// Clears the cached key so the next encryption or decryption reads the key file again, for example
    /// after a restore has replaced the key.
    /// </summary>
    internal void ResetKeyCache()
    {
        lock (_gate)
        {
            _key = null;
        }
    }

    internal string KeyFilePath => _keyFilePath;

    internal string Protect(Guid accountId, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        byte[] key = GetKey();
        byte[] plaintext = Encoding.UTF8.GetBytes(value);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagSizeBytes];
        byte[] associatedData = AssociatedData(accountId, name);
        using (AesGcm aes = new(key, TagSizeBytes))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }

        byte[] combined = new byte[NonceSizeBytes + TagSizeBytes + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSizeBytes);
        Buffer.BlockCopy(tag, 0, combined, NonceSizeBytes, TagSizeBytes);
        Buffer.BlockCopy(ciphertext, 0, combined, NonceSizeBytes + TagSizeBytes, ciphertext.Length);
        return CipherPrefix + Convert.ToBase64String(combined);
    }

    internal bool TryUnprotect(Guid accountId, string name, string protectedValue, out string? value)
    {
        value = null;
        if (string.IsNullOrEmpty(protectedValue) || !protectedValue.StartsWith(CipherPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] combined;
        try
        {
            combined = Convert.FromBase64String(protectedValue[CipherPrefix.Length..]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (combined.Length < NonceSizeBytes + TagSizeBytes)
        {
            return false;
        }

        byte[] key;
        try
        {
            key = GetKey();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            return false;
        }

        int cipherLength = combined.Length - NonceSizeBytes - TagSizeBytes;
        byte[] nonce = combined[..NonceSizeBytes];
        byte[] tag = combined[NonceSizeBytes..(NonceSizeBytes + TagSizeBytes)];
        byte[] ciphertext = combined[(NonceSizeBytes + TagSizeBytes)..];
        byte[] plaintext = new byte[cipherLength];
        try
        {
            using AesGcm aes = new(key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, AssociatedData(accountId, name));
            value = Encoding.UTF8.GetString(plaintext);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static byte[] AssociatedData(Guid accountId, string name)
    {
        return Encoding.UTF8.GetBytes(accountId.ToString("D", CultureInfo.InvariantCulture) + "\n" + name);
    }

    private byte[] GetKey()
    {
        lock (_gate)
        {
            if (_key is not null)
            {
                return _key;
            }

            byte[]? loaded = TryReadKey(_keyFilePath);
            if (loaded is null)
            {
                loaded = CreateKey(_keyFilePath);
            }

            _key = loaded;
            return _key;
        }
    }

    private static byte[]? TryReadKey(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length != KeySizeBytes)
        {
            throw new InvalidOperationException(
                "AccountSecretProtector: the key file '" + path + "' has " + bytes.Length.ToString(CultureInfo.InvariantCulture)
                + " bytes instead of " + KeySizeBytes.ToString(CultureInfo.InvariantCulture) + ".");
        }

        return bytes;
    }

    private static byte[] CreateKey(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        byte[] key = RandomNumberGenerator.GetBytes(KeySizeBytes);
        try
        {
            using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(key, 0, key.Length);
            stream.Flush(flushToDisk: true);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another process created the key between the check and the write; use the file it wrote.
            return TryReadKey(path)
                ?? throw new InvalidOperationException("AccountSecretProtector: the key file '" + path + "' could not be read after a concurrent creation.");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return key;
    }
}
