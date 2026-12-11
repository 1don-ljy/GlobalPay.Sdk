using System.Security.Cryptography;
using System.Text;

namespace GlobalPay.Security;

/// <summary>
/// Cross-framework cryptographic utilities supporting .NET Framework 4.6.2, .NET Standard 2.0, and .NET 8+ Native AOT.
/// Uses zero-allocation Span APIs on .NET 8+ and constant-time comparison to prevent timing side-channel attacks.
/// </summary>
public static class CryptoHelper
{
    /// <summary>
    /// Computes lowercase hex-encoded HMAC-SHA256 signature.
    /// Used by Airwallex, MoMo Pay, and ZaloPay.
    /// </summary>
    public static string ComputeHmacSha256Hex(string secretKey, string payload)
    {
        if (secretKey is null) throw new ArgumentNullException(nameof(secretKey));
        if (payload is null) throw new ArgumentNullException(nameof(payload));

#if NET8_0_OR_GREATER
        byte[] keyBytes = Encoding.UTF8.GetBytes(secretKey);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(keyBytes, payloadBytes, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
#else
        byte[] keyBytes = Encoding.UTF8.GetBytes(secretKey);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
        using var hmac = new HMACSHA256(keyBytes);
        byte[] hash = hmac.ComputeHash(payloadBytes);
        return ToLowerHex(hash);
#endif
    }

    /// <summary>
    /// Computes lowercase hex-encoded HMAC-SHA256 signature directly over a UTF-8 prefix + raw byte payload.
    /// Ideal for webhook verification (e.g. Airwallex timestamp + raw body bytes).
    /// </summary>
    public static string ComputeHmacSha256Hex(string secretKey, string prefix, ReadOnlySpan<byte> rawBody)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secretKey);
        byte[] prefixBytes = Encoding.UTF8.GetBytes(prefix);
        byte[] combined = new byte[prefixBytes.Length + rawBody.Length];
        Buffer.BlockCopy(prefixBytes, 0, combined, 0, prefixBytes.Length);
        rawBody.CopyTo(combined.AsSpan(prefixBytes.Length));

#if NET8_0_OR_GREATER
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(keyBytes, combined, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
#else
        using var hmac = new HMACSHA256(keyBytes);
        byte[] hash = hmac.ComputeHash(combined);
        return ToLowerHex(hash);
#endif
    }

    /// <summary>
    /// Computes Base64-encoded HMAC-SHA256 signature.
    /// </summary>
    public static string ComputeHmacSha256Base64(string secretKey, string payload)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secretKey);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
#if NET8_0_OR_GREATER
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(keyBytes, payloadBytes, hash);
        return Convert.ToBase64String(hash);
#else
        using var hmac = new HMACSHA256(keyBytes);
        byte[] hash = hmac.ComputeHash(payloadBytes);
        return Convert.ToBase64String(hash);
#endif
    }

    /// <summary>
    /// Constant-time comparison of two ASCII/hex signature strings (case-insensitive for hex) to prevent timing attacks.
    /// </summary>
    public static bool FixedTimeEqualsAsciiCaseInsensitive(string? expected, string? actual)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual))
        {
            return false;
        }

        string normExpected = expected!.Trim().ToLowerInvariant();
        string normActual = actual!.Trim().ToLowerInvariant();

        byte[] left = Encoding.ASCII.GetBytes(normExpected);
        byte[] right = Encoding.ASCII.GetBytes(normActual);

#if NET8_0_OR_GREATER
        return CryptographicOperations.FixedTimeEquals(left, right);
#else
        if (left.Length != right.Length)
        {
            return false;
        }

        int diff = 0;
        for (int i = 0; i < left.Length; i++)
        {
            diff |= left[i] ^ right[i];
        }

        return diff == 0;
#endif
    }

#if !NET8_0_OR_GREATER
    private static string ToLowerHex(byte[] bytes)
    {
        char[] c = new char[bytes.Length * 2];
        const string hexAlphabet = "0123456789abcdef";
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            c[i * 2] = hexAlphabet[b >> 4];
            c[i * 2 + 1] = hexAlphabet[b & 0x0F];
        }
        return new string(c);
    }
#endif
}
