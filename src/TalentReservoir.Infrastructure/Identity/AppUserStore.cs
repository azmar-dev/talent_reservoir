using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// Identity store with two hardening changes (doc 06 §3):
/// recovery codes are stored as peppered HMAC-SHA256 hashes (Identity stores them in clear text by default), and the
/// authenticator key is encrypted with Data Protection.
/// </summary>
public sealed class AppUserStore(
    AppDbContext context, IDataProtectionProvider dataProtection, Configuration.TalentReservoirSettings settings, IdentityErrorDescriber? describer = null)
    : UserStore<AppUser, AppRole, AppDbContext, Guid>(context, describer)
{
    private readonly IDataProtector _keyProtector = dataProtection.CreateProtector("TalentReservoir.Identity.AuthenticatorKey.v1");

    public override Task ReplaceCodesAsync(AppUser user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken = default) =>
        base.ReplaceCodesAsync(user, recoveryCodes.Select(c => SecureTokens.HashRecoveryCode(c, settings.RecoveryCodePepper)), cancellationToken);

    /// <summary>Peppered codes first; codes issued before the pepper still work once each (then the user gets new ones).</summary>
    public override async Task<bool> RedeemCodeAsync(AppUser user, string code, CancellationToken cancellationToken = default) =>
        (settings.RecoveryCodePepper is { } pepper && await base.RedeemCodeAsync(user, SecureTokens.HashRecoveryCode(code, pepper), cancellationToken))
        || await base.RedeemCodeAsync(user, SecureTokens.HashRecoveryCode(code), cancellationToken);

    public override Task SetAuthenticatorKeyAsync(AppUser user, string key, CancellationToken cancellationToken = default) =>
        base.SetAuthenticatorKeyAsync(user, _keyProtector.Protect(key), cancellationToken);

    public override async Task<string?> GetAuthenticatorKeyAsync(AppUser user, CancellationToken cancellationToken = default)
    {
        var stored = await base.GetAuthenticatorKeyAsync(user, cancellationToken);
        return stored is null ? null : _keyProtector.Unprotect(stored);
    }
}
