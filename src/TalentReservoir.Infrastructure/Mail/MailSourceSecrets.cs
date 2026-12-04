using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// Encrypts the secret part of mail-source credentials with Data Protection (rule 7). The purpose includes the
/// org and source ids, so ciphertext copied to another row or org does not decrypt. The API only encrypts;
/// decryption happens in the Worker (ADR 0003).
/// </summary>
public sealed class MailSourceSecrets(IDataProtectionProvider provider)
{
    private const string Purpose = "TalentReservoir.MailSource.Secret.v1";

    private IDataProtector For(Guid orgId, Guid sourceId) => provider.CreateProtector(Purpose, orgId.ToString(), sourceId.ToString());

    public byte[] Protect(Guid orgId, Guid sourceId, MailSecret secret) =>
        For(orgId, sourceId).Protect(JsonSerializer.SerializeToUtf8Bytes(secret));

    public MailSecret Unprotect(Guid orgId, Guid sourceId, byte[] cipher)
    {
        try
        {
            return JsonSerializer.Deserialize<MailSecret>(For(orgId, sourceId).Unprotect(cipher)) ?? new MailSecret();
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        {
            throw new MailSourceException("The stored credentials could not be decrypted. Enter them again.", permanent: true, inner: e);
        }
    }

    /// <summary>Worker only: the source's full settings, secret included.</summary>
    public MailSourceConfig ConfigOf(MailSource source)
    {
        var secret = Unprotect(source.OrgId, source.Id, source.ConfigEncrypted);
        return new MailSourceConfig(source.Id, source.Kind, source.Address, source.Folder, new MailCredentials
        {
            TenantId = source.TenantId,
            ClientId = source.ClientId,
            ClientSecret = secret.ClientSecret,
            CertificatePfxBase64 = secret.CertificatePfxBase64,
            CertificatePassword = secret.CertificatePassword,
        });
    }
}
