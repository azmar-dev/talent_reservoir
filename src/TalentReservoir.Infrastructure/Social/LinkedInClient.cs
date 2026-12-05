using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Social;

/// <summary>
/// LinkedIn Community Management API for one company page (doc 07 §4). Worker only (ADR 0003), and only when
/// TALENT_RESERVOIR_LINKEDIN_API is on: until LinkedIn approves the app, posts are made by hand (ManualOnly).
/// </summary>
public sealed class LinkedInClient(HttpClient http, TalentReservoirSettings settings)
{
    public const string HttpClientName = "social-linkedin";
    public static readonly string[] Scopes = ["w_organization_social", "r_organization_social"];
    private const long MaxResponseBytes = 1024 * 1024;

    private SocialSettings S => settings.Social;

    public static Uri AuthorizeUrl(SocialSettings s, string clientId, Uri redirectUri, string state) =>
        new(s.LinkedInAuthUrl, "oauth/v2/authorization?" + FacebookClient.Query(
            ("response_type", "code"), ("client_id", clientId), ("redirect_uri", redirectUri.AbsoluteUri), ("state", state), ("scope", string.Join(' ', Scopes))));

    public Task<SocialToken> ExchangeCodeAsync(string clientId, string secret, Uri redirectUri, string code, CancellationToken ct) =>
        TokenAsync(secret, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri.AbsoluteUri, ["client_id"] = clientId, ["client_secret"] = secret,
        }, ct);

    public Task<SocialToken> RefreshAsync(string clientId, string secret, string refreshToken, CancellationToken ct) =>
        TokenAsync(secret, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = clientId, ["client_secret"] = secret,
        }, ct);

    /// <summary>The health check: the token may read the organization's posts.</summary>
    public async Task CheckAsync(string orgId, string token, CancellationToken ct)
    {
        using var req = Rest(HttpMethod.Get, $"rest/posts?q=author&count=1&author={Uri.EscapeDataString(Urn(orgId))}", token);
        req.Headers.Add("X-RestLi-Method", "FINDER");
        using var resp = await SendAsync(req, ct);
        await EnsureAsync(resp, null, ct);
    }

    /// <summary>Uploads the card (if any) and creates the post. Returns the post URN and its address.</summary>
    public async Task<(string Id, string Url)> PublishAsync(string orgId, string token, string text, byte[]? png, CancellationToken ct)
    {
        var author = Urn(orgId);
        string? imageUrn = null;
        if (png is not null)
        {
            using var init = Rest(HttpMethod.Post, "rest/images?action=initializeUpload", token);
            init.Content = Json(new JsonObject { ["initializeUploadRequest"] = new JsonObject { ["owner"] = author } });
            using var initResp = await SendAsync(init, ct);
            var value = (await EnsureAsync(initResp, null, ct)).GetProperty("value");
            var uploadUrl = FacebookClient.Str(value, "uploadUrl");
            imageUrn = FacebookClient.Str(value, "image");
            if (uploadUrl is null || imageUrn is null || !imageUrn.StartsWith("urn:li:image:", StringComparison.Ordinal))
                throw new SocialApiException("LinkedIn did not return an image upload address.", SocialFailure.Transient);
            // The upload address comes from the answer: only LinkedIn's own hosts get the token and the bytes.
            if (!IsUploadUrl(uploadUrl, out var upload))
                throw new SocialApiException("LinkedIn returned an unexpected upload address.", SocialFailure.Rejected);
            using var put = new HttpRequestMessage(HttpMethod.Put, upload) { Content = new ByteArrayContent(png) };
            put.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            put.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var putResp = await SendAsync(put, ct);
            await EnsureAsync(putResp, null, ct);
        }

        var post = new JsonObject
        {
            ["author"] = author,
            ["commentary"] = Domain.Social.PostRules.EscapeLinkedInCommentary(text),
            ["visibility"] = "PUBLIC",
            ["distribution"] = new JsonObject { ["feedDistribution"] = "MAIN_FEED", ["targetEntities"] = new JsonArray(), ["thirdPartyDistributionChannels"] = new JsonArray() },
            ["lifecycleState"] = "PUBLISHED",
            ["isReshareDisabledByAuthor"] = false,
        };
        if (imageUrn is not null) post["content"] = new JsonObject { ["media"] = new JsonObject { ["id"] = imageUrn } };
        using var create = Rest(HttpMethod.Post, "rest/posts", token);
        create.Content = Json(post);
        using var resp = await SendAsync(create, ct);
        await EnsureAsync(resp, null, ct);
        var id = resp.Headers.TryGetValues("x-restli-id", out var ids) ? ids.FirstOrDefault() : null;
        if (id is null || id.Length > 200 || !(id.StartsWith("urn:li:share:", StringComparison.Ordinal) || id.StartsWith("urn:li:ugcPost:", StringComparison.Ordinal)))
            throw new SocialApiException("LinkedIn accepted the post but did not say where it is.", SocialFailure.Rejected);
        return (id, $"https://www.linkedin.com/feed/update/{id}/");
    }

    public bool IsUploadUrl(string url, out Uri uri)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out uri!) || uri.UserInfo.Length > 0) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        var linkedIn = uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && (host == "linkedin.com" || host.EndsWith(".linkedin.com", StringComparison.Ordinal));
        // The configured API host is trusted too (a test fake, or a proxy the operator set).
        var configured = uri.Scheme == S.LinkedInApiUrl.Scheme && string.Equals(host, S.LinkedInApiUrl.IdnHost, StringComparison.OrdinalIgnoreCase) && uri.Port == S.LinkedInApiUrl.Port;
        return linkedIn || configured;
    }

    public static string Urn(string orgId) =>
        orgId.Length is > 0 and <= 20 && orgId.All(char.IsAsciiDigit) ? $"urn:li:organization:{orgId}"
            : throw new SocialApiException("The LinkedIn organization id must be a number.", SocialFailure.Rejected);

    private HttpRequestMessage Rest(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, new Uri(S.LinkedInApiUrl, path));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("LinkedIn-Version", S.LinkedInVersion);
        req.Headers.Add("X-Restli-Protocol-Version", "2.0.0");
        return req;
    }

    private static StringContent Json(JsonNode node) => new(node.ToJsonString(), Encoding.UTF8, "application/json");

    private async Task<SocialToken> TokenAsync(string secret, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(S.LinkedInAuthUrl, "oauth/v2/accessToken")) { Content = new FormUrlEncodedContent(form) };
        using var resp = await SendAsync(req, ct);
        var json = await EnsureAsync(resp, secret, ct);
        var token = FacebookClient.Str(json, "access_token") ?? throw new SocialApiException("LinkedIn did not return a token.", SocialFailure.Rejected);
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? At(string name) => json.TryGetProperty(name, out var v) && v.TryGetInt64(out var s) && s > 0 ? now.AddSeconds(s) : null;
        return new SocialToken(token, At("expires_in"), FacebookClient.Str(json, "refresh_token"), At("refresh_token_expires_in"));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException e)
        {
            throw new SocialApiException("LinkedIn could not be reached.", SocialFailure.Transient, e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new SocialApiException("LinkedIn did not answer in time.", SocialFailure.Transient, e);
        }
    }

    private static async Task<JsonElement> EnsureAsync(HttpResponseMessage resp, string? secret, CancellationToken ct)
    {
        // Bounded even without a Content-Length (chunked answers), review P10 L3.
        var bytes = await Http.HttpBodies.ReadBoundedAsync(resp.Content, MaxResponseBytes, ct)
            ?? throw new SocialApiException("LinkedIn sent an unexpectedly large answer.", SocialFailure.Transient);
        JsonElement json = default;
        if (bytes.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(bytes);
                json = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                if (resp.IsSuccessStatusCode && resp.Content.Headers.ContentType?.MediaType == "application/json")
                    throw new SocialApiException("LinkedIn sent an answer that could not be read.", SocialFailure.Transient);
            }
        }
        if (resp.IsSuccessStatusCode) return json;
        var message = FacebookClient.Str(json, "message") ?? FacebookClient.Str(json, "error_description");
        var detail = message is null ? "" : " " + FacebookClient.Sanitize(message, secret);
        throw resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new SocialApiException("LinkedIn no longer accepts the connection; connect again." + detail, SocialFailure.Auth),
            HttpStatusCode.Forbidden => new SocialApiException("The connection lacks a LinkedIn permission (is the app approved, and is the person a page admin?)." + detail, SocialFailure.Auth),
            HttpStatusCode.TooManyRequests => new SocialApiException("LinkedIn is limiting requests; trying again later." + detail, SocialFailure.Transient),
            HttpStatusCode.BadRequest when FacebookClient.Str(json, "error") is "invalid_grant" =>
                new SocialApiException("LinkedIn no longer accepts the connection; connect again." + detail, SocialFailure.Auth),
            >= HttpStatusCode.InternalServerError => new SocialApiException($"LinkedIn answered {(int)resp.StatusCode}." + detail, SocialFailure.Transient),
            _ => new SocialApiException($"LinkedIn refused the request ({(int)resp.StatusCode})." + detail, SocialFailure.Rejected),
        };
    }
}
