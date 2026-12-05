using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Social;

/// <summary>A Page the connecting person manages. The token is a Page token (never sent to the browser).</summary>
public sealed record FacebookPage(string Id, string Name, string? Link, string? AccessToken);

/// <summary>An access token and when it stops working (null: no expiry given, as for long-lived Page tokens).</summary>
public sealed record SocialToken(string AccessToken, DateTimeOffset? ExpiresAt, string? RefreshToken = null, DateTimeOffset? RefreshExpiresAt = null);

/// <summary>
/// Facebook Graph API for one Page (doc 07 §3). Worker only (ADR 0003). Tokens go in the Authorization header or a
/// POST body, never in a URL; every call with a token carries appsecret_proof, so a leaked token alone is not enough.
/// </summary>
public sealed class FacebookClient(HttpClient http, TalentReservoirSettings settings)
{
    public const string HttpClientName = "social-facebook";
    public static readonly string[] Scopes = ["pages_manage_posts", "pages_read_engagement", "pages_show_list"];
    private const long MaxResponseBytes = 1024 * 1024;

    private Uri Api(string path) => new(settings.Social.FacebookGraphUrl, $"{settings.Social.FacebookGraphVersion}/{path}");

    /// <summary>The Login dialog address the Admin's browser is sent to (built by the API, no call made).</summary>
    public static Uri AuthorizeUrl(SocialSettings s, string appId, Uri redirectUri, string state, string codeChallenge) =>
        new(s.FacebookDialogUrl, $"{s.FacebookGraphVersion}/dialog/oauth?" + Query(
            ("client_id", appId), ("redirect_uri", redirectUri.AbsoluteUri), ("state", state), ("response_type", "code"),
            ("scope", string.Join(',', Scopes)), ("code_challenge", codeChallenge), ("code_challenge_method", "S256")));

    public async Task<SocialToken> ExchangeCodeAsync(string appId, string appSecret, Uri redirectUri, string code, string verifier, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Post, Api("oauth/access_token"), null, appSecret, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = appId, ["client_secret"] = appSecret, ["redirect_uri"] = redirectUri.AbsoluteUri, ["code"] = code, ["code_verifier"] = verifier,
        }), ct);
        return Token(json);
    }

    /// <summary>Short-lived user token → long-lived user token (about 60 days); Page tokens got from it do not expire.</summary>
    public async Task<SocialToken> LongLivedAsync(string appId, string appSecret, string userToken, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Post, Api("oauth/access_token"), null, appSecret, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "fb_exchange_token", ["client_id"] = appId, ["client_secret"] = appSecret, ["fb_exchange_token"] = userToken,
        }), ct);
        return Token(json);
    }

    public async Task<List<FacebookPage>> PagesAsync(string userToken, string appSecret, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Get, Api("me/accounts?fields=id,name,link,access_token&limit=100&" + Proof(userToken, appSecret)), userToken, appSecret, null, ct);
        var pages = new List<FacebookPage>();
        if (json.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            foreach (var p in data.EnumerateArray())
                if (Str(p, "id") is { } id && IsId(id))
                    pages.Add(new FacebookPage(id, Str(p, "name") ?? id, Str(p, "link"), Str(p, "access_token")));
        return pages;
    }

    /// <summary>The daily health check (doc 07 §3): the Page token still answers.</summary>
    public async Task<(string Id, string Name)> CheckAsync(string pageToken, string appSecret, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Get, Api("me?fields=id,name&" + Proof(pageToken, appSecret)), pageToken, appSecret, null, ct);
        return (Str(json, "id") ?? "", Str(json, "name") ?? "");
    }

    /// <summary>Publishes the post: with the card as a photo post, or text only. Returns the post id and its address.</summary>
    public async Task<(string Id, string Url)> PublishAsync(string pageId, string pageToken, string appSecret, string message, byte[]? png, CancellationToken ct)
    {
        if (!IsId(pageId)) throw new SocialApiException("The connected Page id is not valid. Connect again.", SocialFailure.Auth);
        HttpContent body;
        Uri uri;
        if (png is not null)
        {
            var form = new MultipartFormDataContent
            {
                { new StringContent(message), "message" },
                { new StringContent("true"), "published" },
                { new StringContent(AppSecretProof(pageToken, appSecret)), "appsecret_proof" },
            };
            var image = new ByteArrayContent(png);
            image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(image, "source", "job.png");
            body = form;
            uri = Api($"{pageId}/photos");
        }
        else
        {
            body = new FormUrlEncodedContent(new Dictionary<string, string> { ["message"] = message, ["appsecret_proof"] = AppSecretProof(pageToken, appSecret) });
            uri = Api($"{pageId}/feed");
        }
        using (body)
        {
            var json = await SendAsync(HttpMethod.Post, uri, pageToken, appSecret, body, ct);
            // Photo posts answer {id: photo id, post_id: PAGEID_POSTID}; feed posts {id: PAGEID_POSTID}.
            var postId = Str(json, "post_id") ?? Str(json, "id");
            if (postId is null || !IsPostId(postId))
                throw new SocialApiException("Facebook accepted the post but did not say where it is.", SocialFailure.Rejected);
            return (postId, $"https://www.facebook.com/{postId}");
        }
    }

    public static string AppSecretProof(string token, string appSecret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), Encoding.UTF8.GetBytes(token)));

    private static string Proof(string token, string appSecret) => "appsecret_proof=" + AppSecretProof(token, appSecret);

    private static bool IsId(string id) => id.Length is > 0 and <= 40 && id.All(char.IsAsciiDigit);

    private static bool IsPostId(string id) => id.Length <= 100 && id.All(c => char.IsAsciiDigit(c) || c == '_') && id.Any(char.IsAsciiDigit);

    private async Task<JsonElement> SendAsync(HttpMethod method, Uri uri, string? token, string appSecret, HttpContent? content, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, uri) { Content = content };
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException e)
        {
            throw new SocialApiException("Facebook could not be reached.", SocialFailure.Transient, e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new SocialApiException("Facebook did not answer in time.", SocialFailure.Transient, e);
        }
        using (resp)
        {
            var json = await ReadJsonAsync(resp, ct);
            if (resp.IsSuccessStatusCode) return json;
            throw ErrorOf(resp.StatusCode, json, appSecret);
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        // Bounded even without a Content-Length (chunked answers), review P10 L3.
        var bytes = await Http.HttpBodies.ReadBoundedAsync(resp.Content, MaxResponseBytes, ct)
            ?? throw new SocialApiException("Facebook sent an unexpectedly large answer.", SocialFailure.Transient);
        if (bytes.Length == 0) return default;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            if (resp.IsSuccessStatusCode) throw new SocialApiException("Facebook sent an answer that could not be read.", SocialFailure.Transient);
            return default;
        }
    }

    /// <summary>Graph error codes (https://developers.facebook.com/docs/graph-api/guides/error-handling).</summary>
    private static SocialApiException ErrorOf(HttpStatusCode status, JsonElement json, string appSecret)
    {
        var error = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var e) ? e : default;
        var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var c) && c.TryGetInt32(out var n) ? n : 0;
        var text = error.ValueKind == JsonValueKind.Object ? Str(error, "message") : null;
        // Facebook's message is useful ("Invalid OAuth access token"), but it is foreign text: keep it short and never echo secrets.
        var detail = text is null ? "" : " " + Sanitize(text, appSecret);
        return code switch
        {
            190 or 102 or 463 or 467 => new SocialApiException("Facebook no longer accepts the connection; connect the Page again." + detail, SocialFailure.Auth),
            4 or 17 or 32 or 613 or 80001 => new SocialApiException("Facebook is limiting requests; trying again later." + detail, SocialFailure.Transient),
            1 or 2 => new SocialApiException("Facebook had a temporary problem." + detail, SocialFailure.Transient),
            10 or (>= 200 and <= 299) => new SocialApiException("The connection lacks a permission Facebook needs for this." + detail, SocialFailure.Auth),
            _ when (int)status >= 500 || status == HttpStatusCode.TooManyRequests => new SocialApiException($"Facebook answered {(int)status}." + detail, SocialFailure.Transient),
            _ => new SocialApiException($"Facebook refused the request ({(int)status})." + detail, SocialFailure.Rejected),
        };
    }

    internal static string Sanitize(string text, string? secret)
    {
        if (!string.IsNullOrEmpty(secret)) text = text.Replace(secret, "…", StringComparison.Ordinal);
        var clean = new string([.. text.Where(ch => !char.IsControl(ch))]);
        return clean.Length <= 200 ? clean : clean[..199] + "…";
    }

    private static SocialToken Token(JsonElement json)
    {
        var token = Str(json, "access_token") ?? throw new SocialApiException("Facebook did not return a token.", SocialFailure.Rejected);
        DateTimeOffset? expires = json.TryGetProperty("expires_in", out var e) && e.TryGetInt64(out var secs) && secs > 0
            ? DateTimeOffset.UtcNow.AddSeconds(secs) : null;
        return new SocialToken(token, expires);
    }

    internal static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static string Query(params (string Key, string Value)[] pairs) =>
        string.Join('&', pairs.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
}
