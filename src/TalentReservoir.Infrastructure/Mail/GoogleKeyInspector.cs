using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using TalentReservoir.Application.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// Reads a Google service account's JSON key as an admin uploads it (ADR 0019): its email, key id and RSA private key.
/// The key is checked to load, then kept encrypted; nothing else in the file is kept. Used by the API, which never
/// contacts Google (ADR 0003).
/// </summary>
public static partial class GoogleKeyInspector
{
    public const int MaxJsonLength = 16 * 1024;

    public sealed record ServiceAccountKey(string ClientEmail, string PrivateKeyId, string PrivateKeyPem)
    {
        public override string ToString() => $"ServiceAccountKey {{ ClientEmail = {ClientEmail} }}";
    }

    public static ServiceAccountKey Read(string json)
    {
        if (json.Length > MaxJsonLength) throw Bad("The key file is too large to be a service account key.");
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw Bad("The key file is not valid JSON. Upload the JSON key downloaded from Google Cloud.");
        }
        if (root.ValueKind != JsonValueKind.Object || Str(root, "type") != "service_account")
            throw Bad("This is not a service account key (\"type\" must be \"service_account\").");
        var email = Str(root, "client_email");
        if (email is null || email.Length > 255 || !ServiceAccountEmail().IsMatch(email))
            throw Bad("The key file has no valid service account email.");
        var keyId = Str(root, "private_key_id");
        if (keyId is null || keyId.Length > 64 || !keyId.All(char.IsAsciiLetterOrDigit))
            throw Bad("The key file has no valid key id.");
        var pem = Str(root, "private_key");
        if (pem is null || pem.Length > 8 * 1024) throw Bad("The key file has no private key.");
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            if (rsa.KeySize < 2048) throw Bad("The private key is too short.");
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            throw Bad("The private key in the file could not be read.");
        }
        return new ServiceAccountKey(email, keyId, pem);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static MailSourceException Bad(string message) => new(message, permanent: true);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}@[a-z0-9][a-z0-9.-]{0,180}\.(iam\.)?gserviceaccount\.com$")]
    private static partial Regex ServiceAccountEmail();
}
