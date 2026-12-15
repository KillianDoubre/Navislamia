using System;
using System.Security.Cryptography;

namespace Navislamia.Game.Security;

/// <summary>Official AuthServer/Aurora/AuroraServer.cpp:1268-1297: MD5(salt + code).
/// The plaintext code never becomes a string. Only the digest is persisted.</summary>
public static class SecurityNoHasher
{
    public static bool IsSixDigits(ReadOnlySpan<byte> code)
    {
        if (code.Length != 6) return false;
        foreach (var digit in code) if (digit < '0' || digit > '9') return false;
        return true;
    }

    public static byte[] Hash(ReadOnlySpan<byte> code, ReadOnlySpan<byte> salt)
    {
        var input = new byte[salt.Length + code.Length];
        try
        {
            salt.CopyTo(input);
            code.CopyTo(input.AsSpan(salt.Length));
            return MD5.HashData(input);
        }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    public static bool Verify(ReadOnlySpan<byte> code, ReadOnlySpan<byte> salt, byte[] expected)
    {
        var actual = Hash(code, salt);
        try
        {
            // Absent/malformed digest still performs the fixed-length comparison.
            Span<byte> missing = stackalloc byte[16];
            missing.Clear();
            var known = expected is { Length: 16 };
            var equal = CryptographicOperations.FixedTimeEquals(actual, known ? expected.AsSpan() : missing);
            return equal & known & IsSixDigits(code);
        }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }
}
