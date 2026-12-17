using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using TalentReservoir.Application.Abstractions;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// Encrypts the system-email secret (Graph client secret or SMTP password) with Data Protection (rule 7, ADR 0029).
/// The purpose includes the org and the row id, so ciphertext copied to another org or row does not decrypt.
/// The API only encrypts; the Worker decrypts (ADR 0003).
/// </summary>
public sealed class EmailSettingsSecrets(IDataProtectionProvider provider)
{
    private const string Purpose = "TalentReservoir.SystemEmail.Secret.v1";

    private IDataProtector For(Guid orgId, Guid settingsId) => provider.CreateProtector(Purpose, orgId.ToString(), settingsId.ToString());

    public byte[] Protect(Guid orgId, Guid settingsId, string secret) =>
        For(orgId, settingsId).Protect(Encoding.UTF8.GetBytes(secret));

    public string Unprotect(Guid orgId, Guid settingsId, byte[] cipher)
    {
        try
        {
            return Encoding.UTF8.GetString(For(orgId, settingsId).Unprotect(cipher));
        }
        catch (CryptographicException e)
        {
            throw new EmailSendException("The saved email secret could not be decrypted. Enter it again on Admin → System email.", e);
        }
    }
}
