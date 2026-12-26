using System.Security.Cryptography;

namespace Navislamia.AuthServer.Accounts;

public static class PasswordHasher
{
    /// <summary>What OWASP asks of PBKDF2 with SHA-256. A hash keeps its own number: an older one is redone at the next login.</summary>
    public const int Iterations = 600_000;
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const string Prefix = "pbkdf2";

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        return $"{Prefix}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>The hash was made with less than what is asked for today.</summary>
    public static bool IsWeak(string stored) => Missing(stored) > 0;

    /// <summary>What verifying <paramref name="stored"/> did not cost, against a hash of today.</summary>
    public static void SpendRest(string password, string stored)
    {
        if (Missing(stored) is > 0 and var missing)
            Rfc2898DeriveBytes.Pbkdf2(password, new byte[SaltSize], missing, HashAlgorithmName.SHA256, HashSize);
    }

    private static int Missing(string stored) =>
        stored?.Split('$') is [Prefix, var iterations, _, _] && int.TryParse(iterations, out var count) ? Iterations - count : 0;

    public static bool Verify(string password, string stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return false;
        }

        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Prefix)
        {
            return false;
        }

        if (!int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);

        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
