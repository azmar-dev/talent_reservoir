using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// Encrypts mail-source credentials with Data Protection (rule 7). The purpose includes the org and source ids,
/// so ciphertext copied to another row or org does not decrypt.
/// </summary>
public sealed class MailSourceSecrets(IDataProtectionProvider provider)
{
    private const string Purpose = "TalentReservoir.MailSource.Credentials.v1";

    private IDataProtector For(Guid orgId, Guid sourceId) => provider.CreateProtector(Purpose, orgId.ToString(), sourceId.ToString());

    public byte[] Protect(Guid orgId, Guid sourceId, MailCredentials credentials) =>
        For(orgId, sourceId).Protect(JsonSerializer.SerializeToUtf8Bytes(credentials));

    public MailCredentials Unprotect(Guid orgId, Guid sourceId, byte[] cipher)
    {
        try
        {
            return JsonSerializer.Deserialize<MailCredentials>(For(orgId, sourceId).Unprotect(cipher)) ?? new MailCredentials();
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        {
            throw new MailSourceException("The stored credentials could not be decrypted. Enter them again.", permanent: true, inner: e);
        }
    }

    public MailSourceConfig ConfigOf(MailSource source) =>
        new(source.Id, source.Kind, source.Address, source.Folder, Unprotect(source.OrgId, source.Id, source.ConfigEncrypted));
}
