using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TalentReservoir.Domain.Social;

namespace TalentReservoir.Infrastructure.Social;

/// <summary>What the connect flow carries between steps (encrypted): the PKCE verifier, the code, the Facebook user token.</summary>
public sealed record SocialPending
{
    public string? Verifier { get; init; }
    public string? Code { get; init; }
    public string? UserToken { get; init; }
    /// <summary>LinkedIn: the code was exchanged and the token stored on the account (a retry must not reuse the code).</summary>
    public bool Exchanged { get; init; }
}

/// <summary>
/// Encrypts app secrets, tokens and the connect flow's state with Data Protection (rule 7). The purpose names the
/// org, the account row and the field, so ciphertext moved to another row, org or field does not decrypt. The API
/// encrypts the app secret and decrypts only the connect flow's pending value (to add the code); tokens and the app
/// secret are decrypted by the Worker alone (ADR 0017 §2).
/// </summary>
public sealed class SocialSecrets(IDataProtectionProvider provider)
{
    private const string Purpose = "TalentReservoir.Social.v1";

    private IDataProtector For(SocialAccount a, string field) => provider.CreateProtector(Purpose, a.OrgId.ToString(), a.Id.ToString(), field);

    public byte[] Protect(SocialAccount a, string field, string value) => For(a, field).Protect(Encoding.UTF8.GetBytes(value));

    public string Unprotect(SocialAccount a, string field, byte[]? cipher)
    {
        if (cipher is not { Length: > 0 }) throw new SocialApiException("The connection is incomplete. Connect again.", SocialFailure.Auth);
        try
        {
            return Encoding.UTF8.GetString(For(a, field).Unprotect(cipher));
        }
        catch (CryptographicException e)
        {
            throw new SocialApiException("The stored credentials could not be decrypted. Enter them again.", SocialFailure.Auth, e);
        }
    }

    public byte[] ProtectPending(SocialAccount a, SocialPending pending) => Protect(a, Fields.Pending, JsonSerializer.Serialize(pending));

    public SocialPending UnprotectPending(SocialAccount a)
    {
        try
        {
            return JsonSerializer.Deserialize<SocialPending>(Unprotect(a, Fields.Pending, a.PendingEncrypted)) ?? new SocialPending();
        }
        catch (JsonException e)
        {
            throw new SocialApiException("The connection attempt could not be read. Connect again.", SocialFailure.Auth, e);
        }
    }

    public static class Fields
    {
        public const string AppSecret = "app_secret";
        public const string Token = "token";
        public const string RefreshToken = "refresh_token";
        public const string Pending = "pending";
    }
}

public enum SocialFailure
{
    /// <summary>Network trouble, rate limit or a server error: try again later.</summary>
    Transient,
    /// <summary>The token or app credentials no longer work: reconnect.</summary>
    Auth,
    /// <summary>The request itself was refused (content, permissions): trying again will not help.</summary>
    Rejected,
}

/// <summary>A Facebook or LinkedIn call failed. The message is safe to show and log (no tokens, no response bodies).</summary>
public sealed class SocialApiException(string message, SocialFailure failure, Exception? inner = null) : Exception(message, inner)
{
    public SocialFailure Failure { get; } = failure;
}
