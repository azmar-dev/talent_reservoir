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
    private const string PendingPurpose = "TalentReservoir.MailSource.AuthPending.v1";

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

    /// <summary>
    /// A Google consent in progress (PKCE verifier, then the returned code). Unlike the credential, the API may read
    /// it: it adds the code. Its own purpose, so it can never be swapped for the credential ciphertext.
    /// </summary>
    public byte[] ProtectPending(Guid orgId, Guid sourceId, MailAuthPending pending) =>
        provider.CreateProtector(PendingPurpose, orgId.ToString(), sourceId.ToString()).Protect(JsonSerializer.SerializeToUtf8Bytes(pending));

    public MailAuthPending UnprotectPending(Guid orgId, Guid sourceId, byte[]? cipher)
    {
        if (cipher is not { Length: > 0 }) return new MailAuthPending();
        try
        {
            return JsonSerializer.Deserialize<MailAuthPending>(
                provider.CreateProtector(PendingPurpose, orgId.ToString(), sourceId.ToString()).Unprotect(cipher)) ?? new MailAuthPending();
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        {
            return new MailAuthPending();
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
            AuthMethod = source.AuthMethod,
            PrivateKeyPem = secret.PrivateKeyPem,
            PrivateKeyId = secret.PrivateKeyId,
            RefreshToken = secret.RefreshToken,
            Password = secret.Password,
        }, source.Kind == MailSourceKind.Imap && source.ImapHost is { } host && source.ImapPort is { } port && source.ImapSecurity is { } security
            ? new ImapServer(host, port, security, source.ImapUsername ?? source.Address, source.ImapCertificatePin)
            : null);
    }
}
