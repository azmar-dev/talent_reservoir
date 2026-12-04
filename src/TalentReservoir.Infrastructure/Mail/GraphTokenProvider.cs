using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// App-only tokens for Microsoft Graph with the client-credentials grant (doc 03 §1.1): a certificate (signed
/// client assertion, preferred) or a client secret. Tokens are cached per source and credential set.
/// </summary>
public sealed partial class GraphTokenProvider(GraphApiSettings settings, IClock clock)
{
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> _cache = new(StringComparer.Ordinal);

    public async Task<string> GetTokenAsync(HttpClient http, MailSourceConfig config, CancellationToken ct)
    {
        var c = config.Credentials;
        if (string.IsNullOrWhiteSpace(c.TenantId) || string.IsNullOrWhiteSpace(c.ClientId))
            throw new MailSourceException("The tenant ID and client ID are required.", permanent: true);
        var key = CacheKey(config);
        if (_cache.TryGetValue(key, out var cached) && clock.UtcNow < cached.Expires) return cached.Token;

        var tokenUrl = new Uri(settings.LoginBase, $"{Uri.EscapeDataString(c.TenantId)}/oauth2/v2.0/token");
        var form = new Dictionary<string, string>
        {
            ["client_id"] = c.ClientId,
            ["scope"] = settings.Scope,
            ["grant_type"] = "client_credentials",
        };
        if (!string.IsNullOrEmpty(c.CertificatePfxBase64))
        {
            form["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            form["client_assertion"] = ClientAssertion(c, tokenUrl, clock.UtcNow);
        }
        else if (!string.IsNullOrEmpty(c.ClientSecret))
        {
            form["client_secret"] = c.ClientSecret;
        }
        else
        {
            throw new MailSourceException("A certificate or a client secret is required.", permanent: true);
        }

        HttpResponseMessage resp;
        try
        {
            using var content = new FormUrlEncodedContent(form);
            resp = await http.PostAsync(tokenUrl, content, ct);
        }
        catch (HttpRequestException e)
        {
            throw new MailSourceException("Microsoft sign-in could not be reached (network error).", inner: e);
        }
        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var error = await ReadErrorAsync(resp, ct);
                var permanent = (int)resp.StatusCode is 400 or 401 or 403;
                throw new MailSourceException($"Microsoft sign-in failed ({(int)resp.StatusCode}{error}). Check the tenant ID, client ID and credential.", permanent);
            }
            var body = await resp.Content.ReadFromJsonAsync<TokenResponse>(ct);
            if (body?.AccessToken is not { Length: > 0 } token)
                throw new MailSourceException("Microsoft sign-in returned no token.");
            _cache[key] = (token, clock.UtcNow.AddSeconds(Math.Max(60, body.ExpiresIn - 300)));
            return token;
        }
    }

    /// <summary>Drops a cached token (after a 401, the token may have been revoked).</summary>
    public void Forget(MailSourceConfig config) => _cache.TryRemove(CacheKey(config), out _);

    /// <summary>
    /// Mail-related application roles carried in an app-only token. Exchange RBAC for Applications grants do not
    /// appear here; an Entra-consented role does, and it is tenant-wide (review M3, ADR 0009 §11).
    /// </summary>
    private static readonly string[] MailRolePrefixes = ["Mail.", "MailboxSettings.", "MailboxFolder.", "MailboxItem.", "full_access_as_app"];

    public static IReadOnlyList<string> TenantWideMailRoles(string accessToken)
    {
        var parts = accessToken.Split('.');
        if (parts.Length != 3) return [];
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (!doc.RootElement.TryGetProperty("roles", out var roles) || roles.ValueKind != JsonValueKind.Array) return [];
            return roles.EnumerateArray().Select(r => r.ValueKind == JsonValueKind.String ? r.GetString()! : "")
                .Where(r => MailRolePrefixes.Any(p => r.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return [];
        }
    }

    /// <summary>Signed JWT client assertion (Microsoft identity platform certificate credentials): PS256, x5t#S256.</summary>
    private static string ClientAssertion(MailCredentials c, Uri audience, DateTimeOffset now)
    {
        using var cert = CertificateInspector.Load(c.CertificatePfxBase64!, c.CertificatePassword);
        using var rsa = cert.GetRSAPrivateKey()!;
        var header = new Dictionary<string, string>
        {
            ["alg"] = "PS256",
            ["typ"] = "JWT",
            ["x5t#S256"] = Base64Url(SHA256.HashData(cert.RawData)),
        };
        var payload = new Dictionary<string, object>
        {
            ["aud"] = audience.ToString(),
            ["iss"] = c.ClientId!,
            ["sub"] = c.ClientId!,
            ["jti"] = Guid.NewGuid().ToString(),
            ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(10).ToUnixTimeSeconds(),
        };
        var signingInput = Base64Url(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return signingInput + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string CacheKey(MailSourceConfig config)
    {
        var c = config.Credentials;
        var material = string.Join('\n', c.TenantId, c.ClientId, c.ClientSecret, c.CertificatePfxBase64, c.CertificatePassword);
        return config.SourceId + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    /// <summary>The OAuth error code and the AADSTS number only; descriptions can be long and are not needed.</summary>
    private static async Task<string> ReadErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var body = await resp.Content.ReadFromJsonAsync<TokenError>(ct);
            var code = body?.Error is { Length: > 0 and <= 64 } e && SafeCode().IsMatch(e) ? e : null;
            var aadsts = body?.Description is { } d && Aadsts().Match(d) is { Success: true } m ? m.Value : null;
            var parts = new[] { code, aadsts }.Where(p => p is not null).ToList();
            return parts.Count == 0 ? "" : ", " + string.Join(' ', parts);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            return "";
        }
    }

    [GeneratedRegex(@"^[a-z_]+$")]
    private static partial Regex SafeCode();

    [GeneratedRegex(@"AADSTS\d{4,8}")]
    private static partial Regex Aadsts();

    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string? AccessToken, [property: JsonPropertyName("expires_in")] int ExpiresIn);

    private sealed record TokenError([property: JsonPropertyName("error")] string? Error, [property: JsonPropertyName("error_description")] string? Description);
}

/// <summary>
/// Graph and sign-in endpoints. Server configuration only (never entered by admins), so a mail source cannot be
/// pointed at another host (SSRF). Sovereign clouds set TALENT_RESERVOIR_GRAPH_URL / _GRAPH_LOGIN_URL.
/// </summary>
public sealed record GraphApiSettings(Uri GraphBase, Uri LoginBase)
{
    public static readonly GraphApiSettings Default = new(new Uri("https://graph.microsoft.com/v1.0/"), new Uri("https://login.microsoftonline.com/"));

    /// <summary>The app-only scope for the Graph host, e.g. <c>https://graph.microsoft.com/.default</c>.</summary>
    public string Scope => $"{GraphBase.GetLeftPart(UriPartial.Authority)}/.default";

    /// <summary>Whether a link returned by Graph (next/delta link) points at the configured Graph API.</summary>
    public bool IsGraphUrl(Uri link) =>
        link.IsAbsoluteUri
        && string.Equals(link.GetLeftPart(UriPartial.Authority), GraphBase.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
        && link.AbsolutePath.StartsWith(GraphBase.AbsolutePath, StringComparison.Ordinal);
}
