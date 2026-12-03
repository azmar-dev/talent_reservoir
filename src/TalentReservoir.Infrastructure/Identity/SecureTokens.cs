using System.Security.Cryptography;
using System.Text;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>Random URL-safe tokens for links; only their SHA-256 is stored.</summary>
public static class SecureTokens
{
    public static string NewToken() => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>Hash of a recovery code, normalised so "abcde-12345" and "ABCDE12345" match.</summary>
    public static string HashRecoveryCode(string code)
    {
        var normalized = new string(code.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
