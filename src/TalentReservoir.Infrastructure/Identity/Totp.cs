using System.Security.Cryptography;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// RFC 6238 TOTP (HMAC-SHA1, 30 s, 6 digits), compatible with authenticator apps. Used to verify a
/// <em>pending</em> key during enrolment and re-enrolment, before it replaces the stored key.
/// </summary>
public static class Totp
{
    public const int Digits = 6;
    public static readonly TimeSpan Step = TimeSpan.FromSeconds(30);

    public static string NewSecret() => Base32.Encode(RandomNumberGenerator.GetBytes(20));

    public static string Compute(byte[] key, long counter)
    {
        Span<byte> msg = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(msg, counter);
        Span<byte> hash = stackalloc byte[20];
#pragma warning disable CA5350 // HMAC-SHA1 is what RFC 6238 authenticator apps use
        HMACSHA1.HashData(key, msg, hash);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static long CounterAt(DateTimeOffset at) => at.ToUnixTimeSeconds() / (long)Step.TotalSeconds;

    /// <summary>Accepts the current step and one step either side (clock drift).</summary>
    public static bool Verify(string base32Secret, string? code, DateTimeOffset now)
    {
        var normalized = (code ?? "").Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (normalized.Length != Digits || !normalized.All(char.IsAsciiDigit)) return false;
        var key = Base32.Decode(base32Secret);
        var counter = CounterAt(now);
        for (var d = -1; d <= 1; d++)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(Compute(key, counter + d)),
                    System.Text.Encoding.ASCII.GetBytes(normalized)))
                return true;
        }
        return false;
    }

    public static string ProvisioningUri(string issuer, string account, string secret) =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}" +
        $"?secret={secret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={(int)Step.TotalSeconds}";
}
