using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Api.Security;

/// <summary>
/// The state Identity's passkey handler needs between "options" and "answer" (ADR 0021), kept in a Data-Protected,
/// 5-minute, HttpOnly, SameSite=Strict cookie. It names its kind (register, sign-in, second step) and user. Each
/// carries a nonce that the server records when it is used, so a challenge is answered once even if the cookie and
/// the answer are replayed (review L1; synced passkeys report a sign count of 0, so the count cannot catch it).
/// One API instance (doc 09), so the used nonces live in memory until their cookie would have expired.
/// Separate from the 2FA cookie.
/// </summary>
public sealed class PasskeyCeremony(IDataProtectionProvider dataProtection, IHostEnvironment env, IClock clock)
{
    public const string Register = "register";
    public const string SignIn = "signin";
    public const string SecondStep = "2fa";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ITimeLimitedDataProtector _protector =
        dataProtection.CreateProtector("TalentReservoir.Identity.PasskeyCeremony.v1").ToTimeLimitedDataProtector();

    private string CookieName => (env.IsDevelopment() ? "" : "__Host-") + "talent-reservoir-passkey";

    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);

    private sealed record State(string Kind, Guid? UserId, string Data, string Nonce);

    public void Start(HttpContext http, string kind, Guid? userId, string? state)
    {
        var value = _protector.Protect(JsonSerializer.Serialize(new State(kind, userId, state ?? "", SecureTokens.NewToken())), Lifetime);
        http.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = !env.IsDevelopment() || http.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            MaxAge = Lifetime,
            IsEssential = true,
        });
    }

    /// <summary>The state for this kind (and user, when given), consumed; null when missing, expired or for something else.</summary>
    public string? Take(HttpContext http, string kind, Guid? userId = null)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var value) || string.IsNullOrEmpty(value)) return null;
        http.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/", Secure = !env.IsDevelopment() || http.Request.IsHttps, SameSite = SameSiteMode.Strict });
        try
        {
            var state = JsonSerializer.Deserialize<State>(_protector.Unprotect(value));
            if (state is null || string.IsNullOrEmpty(state.Nonce) || !MarkUsed(state.Nonce)) return null;
            return state.Kind == kind && state.UserId == userId ? state.Data : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException)
        {
            return null;
        }
    }

    /// <summary>False when this nonce was already used. Expired entries are dropped as new ones arrive.</summary>
    private bool MarkUsed(string nonce)
    {
        var now = clock.UtcNow;
        foreach (var (key, expires) in _used)
            if (expires <= now) _used.TryRemove(key, out _);
        return _used.TryAdd(nonce, now + Lifetime);
    }

    /// <summary>A WebAuthn relying party is a host name: an IP address (the local demo at 127.0.0.1) cannot be one.</summary>
    public static bool Available(TalentReservoirSettings settings) => Uri.CheckHostName(settings.PublicUrl.Host) == UriHostNameType.Dns;

    /// <summary>The Identity passkey options of ADR 0021.</summary>
    public static void Configure(IdentityPasskeyOptions o, TalentReservoirSettings settings)
    {
        o.ServerDomain = settings.PublicUrl.Host;
        o.UserVerificationRequirement = "required"; // a PIN or biometric: the passkey alone is two factors
        o.ResidentKeyRequirement = "required";      // discoverable, for passwordless sign-in
        o.AttestationConveyancePreference = "none";
        o.AuthenticatorTimeout = Lifetime;
        // The configured address, not the request's Host behind the proxy; never from a cross-origin frame.
        var origin = settings.PublicUrl.GetLeftPart(UriPartial.Authority);
        o.ValidateOrigin = ctx => ValueTask.FromResult(!ctx.CrossOrigin && string.Equals(ctx.Origin, origin, StringComparison.Ordinal));
    }
}
