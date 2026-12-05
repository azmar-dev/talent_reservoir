using System.Security.Cryptography;
using System.Text;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>Random URL-safe tokens for links; only their SHA-256 is stored.</summary>
public static class SecureTokens
{
    public static string NewToken() => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>
    /// Hash of a recovery code, normalised so "abcde-12345" and "ABCDE12345" match. With a pepper (a server secret,
    /// review P1 L5) it is HMAC-SHA256, so a database copy alone cannot be brute-forced; "h1:" marks that form.
    /// Without one it is the legacy plain SHA-256 (codes issued before the pepper existed).
    /// </summary>
    public static string HashRecoveryCode(string code, string? pepper = null)
    {
        var normalized = Encoding.UTF8.GetBytes(new string(code.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant());
        return pepper is null
            ? Convert.ToHexString(SHA256.HashData(normalized))
            : "h1:" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(pepper), normalized));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
