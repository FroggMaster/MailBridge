using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MailBridge.Core.Security;

/// <summary>Hashes and verifies the local protocol passwords.</summary>
/// <remarks>
/// PBKDF2-HMAC-SHA256 with a per credential salt. The algorithm, the
/// iteration count and the salt are stored with the hash, so the format can be
/// upgraded later without migrating every credential at once.
/// </remarks>
public static class PasswordHasher
{
    /// <summary>The default number of iterations.</summary>
    public const int DefaultIterations = 600_000;

    private const int SaltBytes = 32;
    private const int KeyBytes = 32;

    /// <summary>Hashes a password.</summary>
    /// <param name="password">The password.</param>
    /// <param name="iterations">The number of iterations, or zero for the default.</param>
    /// <returns>The hash, the salt and the iteration count.</returns>
    public static (string Hash, string Salt, int Iterations) Hash(string password, int iterations = 0)
    {
        ArgumentNullException.ThrowIfNull(password);
        int rounds = iterations > 0 ? iterations : DefaultIterations;
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] key = Derive(password, salt, rounds);
        return (Convert.ToBase64String(key), Convert.ToBase64String(salt), rounds);
    }

    /// <summary>Verifies a password against a stored hash.</summary>
    /// <param name="password">The password to check.</param>
    /// <param name="hash">The stored hash.</param>
    /// <param name="salt">The stored salt.</param>
    /// <param name="iterations">The stored iteration count.</param>
    /// <returns>Whether the password matches.</returns>
    public static bool Verify(string password, string hash, string salt, int iterations)
    {
        if (string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(salt) || iterations <= 0)
        {
            return false;
        }

        byte[] saltBytes;
        byte[] expected;
        try
        {
            saltBytes = Convert.FromBase64String(salt);
            expected = Convert.FromBase64String(hash);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] actual = Derive(password, saltBytes, iterations);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static byte[] Derive(string password, byte[] salt, int iterations)
    {
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            KeyBytes);
    }
}
