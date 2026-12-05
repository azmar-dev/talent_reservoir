using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using TalentReservoir.Application.Abstractions;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// Tokens Identity does not provide, stored in user_tokens:
/// <list type="bullet">
/// <item>"This wasn't me" lock links (7 days). Independent of the security stamp, so they still work after
/// the change they report rotated it. Only the SHA-256 is stored.</item>
/// <item>The pending authenticator key during (re-)enrolment (15 minutes), encrypted with Data Protection.
/// The current key is replaced only after a code from the new app verifies.</item>
/// </list>
/// </summary>
public sealed class AccountTokens(UserManager<AppUser> users, IDataProtectionProvider dataProtection, IClock clock)
{
    private const string Provider = "TalentReservoir";
    private const string PendingKeyName = "pending_authenticator";
    public static readonly TimeSpan LockLinkLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan PendingKeyLifetime = TimeSpan.FromMinutes(15);

    private readonly IDataProtector _protector = dataProtection.CreateProtector("TalentReservoir.Identity.PendingAuthenticator.v1");

    /// <summary>Unexpired lock links kept per purpose: a later change must not cancel the link in an earlier email (review L2).</summary>
    public const int MaxLockLinksPerPurpose = 10;

    public async Task<string> CreateLockTokenAsync(AppUser user, string purpose)
    {
        var token = SecureTokens.NewToken();
        var entry = Convert.ToHexString(SecureTokens.Hash(token)) + "|" + (clock.UtcNow + LockLinkLifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var kept = (await LockEntriesAsync(user, purpose)).TakeLast(MaxLockLinksPerPurpose - 1).Select(e => e.Raw);
        await users.SetAuthenticationTokenAsync(user, Provider, "lock:" + purpose, string.Join(';', kept.Append(entry)));
        return token;
    }

    /// <summary>True if <paramref name="token"/> matches an unexpired lock link of any purpose; that link is then consumed.</summary>
    public async Task<bool> RedeemLockTokenAsync(AppUser user, string token)
    {
        var hash = SecureTokens.Hash(token);
        foreach (var purpose in LockPurposes.All)
        {
            var entries = await LockEntriesAsync(user, purpose);
            var match = entries.FirstOrDefault(e => CryptographicOperations.FixedTimeEquals(e.Hash, hash));
            if (match is null) continue;
            var rest = entries.Where(e => !ReferenceEquals(e, match)).Select(e => e.Raw).ToList();
            if (rest.Count == 0) await users.RemoveAuthenticationTokenAsync(user, Provider, "lock:" + purpose);
            else await users.SetAuthenticationTokenAsync(user, Provider, "lock:" + purpose, string.Join(';', rest));
            return true;
        }
        return false;
    }

    private sealed record LockEntry(byte[] Hash, string Raw);

    private async Task<List<LockEntry>> LockEntriesAsync(AppUser user, string purpose)
    {
        var stored = await users.GetAuthenticationTokenAsync(user, Provider, "lock:" + purpose);
        var now = clock.UtcNow.ToUnixTimeSeconds();
        var list = new List<LockEntry>();
        foreach (var raw in (stored ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.Split('|') is not [var hex, var exp]) continue;
            if (!long.TryParse(exp, CultureInfo.InvariantCulture, out var expiry) || now >= expiry) continue;
            try { list.Add(new LockEntry(Convert.FromHexString(hex), raw)); }
            catch (FormatException) { }
        }
        return list;
    }

    public async Task<string> CreatePendingAuthenticatorKeyAsync(AppUser user)
    {
        var secret = Totp.NewSecret();
        var expiry = (clock.UtcNow + PendingKeyLifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        await users.SetAuthenticationTokenAsync(user, Provider, PendingKeyName, _protector.Protect(secret + "|" + expiry));
        return secret;
    }

    public async Task<string?> GetPendingAuthenticatorKeyAsync(AppUser user)
    {
        var stored = await users.GetAuthenticationTokenAsync(user, Provider, PendingKeyName);
        if (stored is null) return null;
        string plain;
        try { plain = _protector.Unprotect(stored); }
        catch (CryptographicException) { return null; }
        return plain.Split('|') is [var secret, var exp]
               && long.TryParse(exp, CultureInfo.InvariantCulture, out var expiry)
               && clock.UtcNow.ToUnixTimeSeconds() < expiry
            ? secret : null;
    }

    public Task ClearPendingAuthenticatorKeyAsync(AppUser user) => users.RemoveAuthenticationTokenAsync(user, Provider, PendingKeyName);
}

public static class LockPurposes
{
    public const string EmailChange = "email_change";
    public const string PasswordChange = "password_change";
    public const string AuthenticatorChange = "authenticator_change";
    public const string PasskeyChange = "passkey_change";
    public static readonly string[] All = [EmailChange, PasswordChange, AuthenticatorChange, PasskeyChange];
}
