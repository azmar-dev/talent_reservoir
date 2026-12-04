using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TalentReservoir.Application.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// Loads an admin-supplied PKCS#12 certificate (no network). Used by the API to check an upload and describe it,
/// and by the Worker to sign client assertions (review L5: the API needs nothing from the token provider).
/// </summary>
public static class CertificateInspector
{
    /// <summary>Throws <see cref="MailSourceException"/> if the file or password is wrong or there is no RSA private key.</summary>
    public static X509Certificate2 Load(string pfxBase64, string? password)
    {
        try
        {
            var bytes = Convert.FromBase64String(pfxBase64);
            var cert = X509CertificateLoader.LoadPkcs12(bytes, password, X509KeyStorageFlags.EphemeralKeySet);
            using var key = cert.GetRSAPrivateKey();
            if (key is null)
            {
                cert.Dispose();
                throw new MailSourceException("The certificate must contain an RSA private key.", permanent: true);
            }
            return cert;
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            throw new MailSourceException("The certificate file or its password is not valid.", permanent: true, inner: e);
        }
    }

    /// <summary>Non-secret description for the UI.</summary>
    public static (string Thumbprint, DateTimeOffset NotAfter) Describe(string pfxBase64, string? password)
    {
        using var cert = Load(pfxBase64, password);
        return (cert.Thumbprint, new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero));
    }
}
