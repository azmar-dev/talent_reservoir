using Microsoft.AspNetCore.Identity;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// Account recovery removes passkeys (ADR 0021): a passkey is a complete sign-in on its own, so an intruder's
/// passkey must not survive the steps a user or admin takes to take the account back.
/// </summary>
public static class PasskeyCleanup
{
    /// <summary>Removes every passkey of the user; returns how many there were.</summary>
    public static async Task<int> RemoveAllPasskeysAsync(this UserManager<AppUser> users, AppUser user)
    {
        var passkeys = await users.GetPasskeysAsync(user);
        foreach (var passkey in passkeys)
        {
            var removed = await users.RemovePasskeyAsync(user, passkey.CredentialId);
            if (!removed.Succeeded)
                throw new InvalidOperationException("A passkey could not be removed: " + string.Join(", ", removed.Errors.Select(e => e.Code)));
        }
        return passkeys.Count;
    }
}
