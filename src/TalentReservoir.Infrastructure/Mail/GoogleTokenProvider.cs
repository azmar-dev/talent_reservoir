using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// Access tokens for the Gmail API (doc 03 §1.2, ADR 0019), Worker only:
/// <list type="bullet">
/// <item>Workspace service account: a JWT signed with its key, impersonating the mailbox (domain-wide delegation).</item>
/// <item>OAuth consent: the refresh token an admin's consent produced.</item>
/// </list>
/// Only the read-only scope is ever asked for. Tokens are cached per source and credential set.
/// </summary>
public sealed class GoogleTokenProvider(GoogleApiSettings settings, IClock clock)
{
    public const string ReadOnlyScope = "https://www.googleapis.com/auth/gmail.readonly";

    /// <summary>Scopes a consent may carry besides read-only mail: sign-in identity only.</summary>
    private static readonly HashSet<string> HarmlessScopes = new(StringComparer.Ordinal)
    {
        ReadOnlyScope, "openid", "email", "profile",
        "https://www.googleapis.com/auth/userinfo.email", "https://www.googleapis.com/auth/userinfo.profile",
    };

    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires, string? Scope)> _cache = new(StringComparer.Ordinal);

    public async Task<string> GetTokenAsync(HttpClient http, MailSourceConfig config, CancellationToken ct) =>
        (await GetAsync(http, config, ct)).Token;

    /// <summary>
    /// Scopes beyond read-only mail and sign-in that the token carries (the consent screen allowed more, e.g. a
    /// client that also asked for full mail access). The connection test refuses such a credential.
    /// </summary>
    public async Task<IReadOnlyList<string>> ExtraScopesAsync(HttpClient http, MailSourceConfig config, CancellationToken ct)
    {
        var scope = (await GetAsync(http, config, ct)).Scope;
        // A consent token must say what it grants: one that does not cannot be checked, so it is refused (review A-L1).
        // Service-account tokens carry only what domain-wide delegation allows for the scope we ask for.
        if (scope is null) return config.Credentials.AuthMethod == MailAuthMethod.OAuthConsent ? ["(scopes not reported)"] : [];
        return [.. scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(s => !HarmlessScopes.Contains(s)).Order(StringComparer.Ordinal)];
    }

    public void Forget(MailSourceConfig config) => _cache.TryRemove(CacheKey(config), out _);

    private async Task<(string Token, DateTimeOffset Expires, string? Scope)> GetAsync(HttpClient http, MailSourceConfig config, CancellationToken ct)
    {
        var key = CacheKey(config);
        if (_cache.TryGetValue(key, out var cached) && clock.UtcNow < cached.Expires) return cached;
        var c = config.Credentials;
        var form = c.AuthMethod switch
        {
            MailAuthMethod.ServiceAccount => new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = Assertion(c, config.Address, settings.TokenUrl, clock.UtcNow),
            },
            MailAuthMethod.OAuthConsent when !string.IsNullOrEmpty(c.RefreshToken) => new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = c.RefreshToken,
                ["client_id"] = c.ClientId ?? "",
                ["client_secret"] = c.ClientSecret ?? "",
            },
            MailAuthMethod.OAuthConsent => throw new MailSourceException("The Google account is not connected yet. Click \"Connect Google account\".", permanent: true),
            _ => throw new MailSourceException("This sign-in method does not apply to Gmail sources.", permanent: true),
        };
        var body = await PostAsync(http, form, ct);
        var entry = (body.AccessToken!, clock.UtcNow.AddSeconds(Math.Max(60, body.ExpiresIn - 300)), body.Scope);
        _cache[key] = entry;
        return entry;
    }

    /// <summary>Exchanges the authorization code an admin's consent returned for a refresh token (PKCE).</summary>
    public async Task<string> ExchangeCodeAsync(HttpClient http, MailCredentials c, string code, string verifier, CancellationToken ct)
    {
        var body = await PostAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["client_id"] = c.ClientId ?? "",
            ["client_secret"] = c.ClientSecret ?? "",
            ["redirect_uri"] = settings.RedirectUri,
        }, ct);
        return body.RefreshToken is { Length: > 0 } refresh
            ? refresh
            : throw new MailSourceException(
                "Google returned no refresh token. Remove this app's access in the Google account (Security → Third-party access) and connect again.",
                permanent: true);
    }

    private async Task<TokenResponse> PostAsync(HttpClient http, Dictionary<string, string> form, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            using var content = new FormUrlEncodedContent(form);
            resp = await http.PostAsync(settings.TokenUrl, content, ct);
        }
        catch (HttpRequestException e)
        {
            throw new MailSourceException("Google sign-in could not be reached (network error).", inner: e);
        }
        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var error = await ReadErrorAsync(resp, ct);
                var permanent = (int)resp.StatusCode is 400 or 401 or 403;
                var hint = error switch
                {
                    "invalid_grant" => " The consent was revoked or expired, or domain-wide delegation is not set up for this mailbox.",
                    "unauthorized_client" => " Domain-wide delegation is missing for this service account and scope.",
                    "invalid_client" => " Check the OAuth client ID and secret.",
                    _ => "",
                };
                throw new MailSourceException($"Google sign-in failed ({(int)resp.StatusCode}{(error is null ? "" : " " + error)}).{hint}", permanent);
            }
            TokenResponse? body;
            try
            {
                body = await resp.Content.ReadFromJsonAsync<TokenResponse>(ct);
            }
            catch (JsonException e)
            {
                throw new MailSourceException("Google sign-in returned a response that is not valid JSON.", inner: e);
            }
            return body is { AccessToken.Length: > 0 } ? body : throw new MailSourceException("Google sign-in returned no token.");
        }
    }

    /// <summary>The OAuth error code only (never the description, which can echo input).</summary>
    private static async Task<string?> ReadErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                   && e.GetString() is { Length: <= 64 } code && code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.')
                ? code
                : null;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The signed JWT a service account trades for a token (RFC 7523), impersonating <paramref name="subject"/>.</summary>
    public static string Assertion(MailCredentials c, string subject, Uri audience, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(c.ClientId) || string.IsNullOrEmpty(c.PrivateKeyPem))
            throw new MailSourceException("The service account key is missing. Upload the JSON key again.", permanent: true);
        var header = new Dictionary<string, string> { ["alg"] = "RS256", ["typ"] = "JWT" };
        if (!string.IsNullOrEmpty(c.PrivateKeyId)) header["kid"] = c.PrivateKeyId;
        var iat = now.ToUnixTimeSeconds();
        var claims = new Dictionary<string, object>
        {
            ["iss"] = c.ClientId,
            ["sub"] = subject,
            ["scope"] = ReadOnlyScope,
            ["aud"] = audience.AbsoluteUri,
            ["iat"] = iat,
            ["exp"] = iat + 3600,
        };
        var signingInput = $"{B64(JsonSerializer.SerializeToUtf8Bytes(header))}.{B64(JsonSerializer.SerializeToUtf8Bytes(claims))}";
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(c.PrivateKeyPem);
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            throw new MailSourceException("The service account key could not be read. Upload the JSON key again.", permanent: true, inner: e);
        }
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signingInput}.{B64(signature)}";
    }

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string CacheKey(MailSourceConfig config)
    {
        var c = config.Credentials;
        var material = $"{config.SourceId}\n{config.Address}\n{c.AuthMethod}\n{c.ClientId}\n{c.PrivateKeyPem}\n{c.RefreshToken}\n{c.ClientSecret}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("scope")] string? Scope);
}

/// <summary>The Google consent link (ADR 0019). Static and network-free: the API builds it, the Worker redeems it.</summary>
public static class GoogleConsent
{
    /// <summary>The consent link (ADR 0019): read-only scope, offline access, PKCE, loopback redirect.</summary>
    public static Uri AuthorizeUrl(GoogleApiSettings settings, string clientId, string address, string state, string challenge)
    {
        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = settings.RedirectUri,
            ["response_type"] = "code",
            ["scope"] = GoogleTokenProvider.ReadOnlyScope,
            ["access_type"] = "offline",
            ["prompt"] = "consent", // always returns a refresh token
            ["login_hint"] = address,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        var qs = string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return new Uri($"{settings.AuthorizeUrl.GetLeftPart(UriPartial.Path)}?{qs}");
    }

}

/// <summary>
/// Google endpoints (server configuration, never admin input). <see cref="RedirectUri"/> is the loopback address of a
/// Google "Desktop app" OAuth client: the browser lands there after consent and the admin pastes that address back.
/// </summary>
public sealed record GoogleApiSettings(Uri GmailBase, Uri TokenUrl, Uri AuthorizeUrl, string RedirectUri)
{
    public static readonly GoogleApiSettings Default = new(
        new Uri("https://gmail.googleapis.com/gmail/v1/"),
        new Uri("https://oauth2.googleapis.com/token"),
        new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
        "http://127.0.0.1");

    /// <summary>
    /// Checked at startup in both hosts (review A-L5). Every Google URL must use https (plain http only for a loopback
    /// test server). The redirect must be the plain loopback address that "Desktop app" clients use.
    /// </summary>
    public GoogleApiSettings Checked()
    {
        foreach (var url in new[] { GmailBase, TokenUrl, AuthorizeUrl })
            if (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback)
                throw new InvalidOperationException("TALENT_RESERVOIR_GMAIL_URL, _GOOGLE_TOKEN_URL and _GOOGLE_AUTH_URL must use https.");
        if (!Uri.TryCreate(RedirectUri, UriKind.Absolute, out var redirect) || redirect.Scheme != Uri.UriSchemeHttp || !redirect.IsLoopback
            || redirect.Host == "localhost" || redirect.AbsolutePath != "/" || redirect.Query.Length > 0 || redirect.UserInfo.Length > 0)
            throw new InvalidOperationException("TALENT_RESERVOIR_GOOGLE_REDIRECT_URI must be a loopback address such as http://127.0.0.1 or http://[::1]:8765.");
        return this;
    }
}
