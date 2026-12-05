using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using TalentReservoir.Infrastructure.Mail;
using WireMock;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Types;
using WireMock.Util;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// An in-memory Gmail API and Google token endpoint (Phase 12) on a loopback port. It behaves like the real one where
/// the source depends on it: paging, a history position that grows with every new message and can expire, part trees
/// with attachments inside attached emails, a service-account JWT that must verify against the key, PKCE code exchange
/// and the scopes a token carries. Every request is logged, so tests can assert that only GETs reach Gmail.
/// </summary>
public sealed class FakeGmail : IAsyncDisposable
{
    public const string Mailbox = "cv@example.test";
    public const string ServiceAccount = "cv-reader@sample-project.iam.gserviceaccount.com";
    public const string ClientId = "123456789012-abcdefghijklmnopqrstuvwxyz012345.apps.googleusercontent.com";
    public const string ClientSecret = "fake-client-secret";
    public const string GoodCode = "good-code";
    public const string BroadCode = "broad-code";
    public const string NoScopeCode = "noscope-code";

    public RSA Key { get; } = RSA.Create(2048);
    public string KeyId { get; } = "0123456789abcdef0123456789abcdef01234567";
    public ConcurrentQueue<(string Method, string Path)> Requests { get; } = new();
    public string ConsentedAccount { get; set; } = Mailbox;
    public bool HistoryExpired { get; set; }

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly object _gate = new();
    private readonly List<Msg> _messages = [];
    private readonly List<(long HistoryId, string MessageId)> _history = [];
    private long _historyId = 1000;

    public sealed record Part(string Filename, string MimeType, byte[] Data, bool Inline = false);

    private sealed record Msg(string Id, DateTimeOffset Received, string From, string Subject, string MessageId, string[] Labels,
        IReadOnlyList<Part> Files, IReadOnlyList<Part> NestedFiles);

    /// <summary>A handler's answer: status and a JSON body.</summary>
    private sealed record Reply(int Status, object? Body);

    private static Reply Json(object body, int statusCode = 200) => new(statusCode, body);

    /// <summary>
    /// WireMock rather than an in-process WebApplication: WebApplicationFactory hooks every host built in the process,
    /// so a second WebApplication would start with the app's settings.
    /// </summary>
    public FakeGmail()
    {
        _server.Given(Request.Create().UsingAnyMethod()).RespondWith(Response.Create().WithCallback(Handle));
        Url = _server.Url!.TrimEnd('/');
        Settings = new GoogleApiSettings(new Uri(Url + "/gmail/v1/"), new Uri(Url + "/token"), new Uri(Url + "/auth"), "http://127.0.0.1");
    }

    private IResponseMessage Handle(IRequestMessage r)
    {
        Requests.Enqueue((r.Method, r.Path));
        Reply reply;
        if (r.Path.StartsWith("/gmail/", StringComparison.Ordinal))
        {
            // Only tokens this fake issued open the mailbox.
            var auth = r.Headers?.TryGetValue("Authorization", out var h) == true ? h.FirstOrDefault() ?? "" : "";
            reply = !auth.StartsWith("Bearer ", StringComparison.Ordinal) || !_tokens.ContainsKey(auth[7..]) ? new Reply(401, null) : Route(r);
        }
        else if (r.Path == "/token" && r.Method == "POST")
        {
            reply = Token(QueryHelpers.ParseQuery(r.Body ?? ""));
        }
        else
        {
            reply = new Reply(404, null);
        }
        var response = new ResponseMessage
        {
            StatusCode = reply.Status,
            BodyData = reply.Body is null ? null : new BodyData { BodyAsString = JsonSerializer.Serialize(reply.Body), DetectedBodyType = BodyType.String, Encoding = Encoding.UTF8 },
        };
        response.AddHeader("Content-Type", "application/json; charset=utf-8");
        return response;
    }

    private Reply Route(IRequestMessage r)
    {
        if (r.Method != "GET") return new Reply(405, null);
        string Q(string name) => r.Query?.TryGetValue(name, out var v) == true ? v.FirstOrDefault() ?? "" : "";
        var path = r.Path["/gmail/v1/users/me/".Length..];
        Match m;
        if (path == "profile") return Json(new { emailAddress = ConsentedAccount, historyId = Hid(), messagesTotal = Count() });
        if (path == "labels") return Json(new { labels = new object[]
        {
            new { id = "INBOX", name = "INBOX", type = "system" },
            new { id = "Label_7", name = "Applications", type = "user" },
        } });
        if ((m = Regex.Match(path, "^labels/([^/]+)$")).Success) return Json(new { id = m.Groups[1].Value, messagesTotal = Count(m.Groups[1].Value) });
        if (path == "messages") return List(Q("labelIds"), Q("maxResults"), Q("pageToken"));
        if (path == "history") return History(Q("startHistoryId"), Q("labelId"), Q("maxResults"), Q("pageToken"));
        if ((m = Regex.Match(path, "^messages/([^/]+)/attachments/([^/]+)$")).Success) return Attachment(m.Groups[1].Value, m.Groups[2].Value);
        if ((m = Regex.Match(path, "^messages/([^/]+)$")).Success) return Get(m.Groups[1].Value);
        return new Reply(404, null);
    }

    public string Url { get; }
    public GoogleApiSettings Settings { get; }

    /// <summary>The JSON key file as Google Cloud hands it out.</summary>
    public string ServiceAccountJson() => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["type"] = "service_account",
        ["project_id"] = "sample-project",
        ["private_key_id"] = KeyId,
        ["private_key"] = Key.ExportPkcs8PrivateKeyPem(),
        ["client_email"] = ServiceAccount,
        ["client_id"] = "100000000000000000001",
        ["token_uri"] = Url + "/token",
    });

    public string Add(string subject, DateTimeOffset received, IReadOnlyList<Part>? files = null, IReadOnlyList<Part>? nested = null,
        string label = "INBOX", string? messageId = null, string from = "Sample Applicant <applicant@example.test>")
    {
        lock (_gate)
        {
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            _messages.Add(new Msg(id, received, from, subject, messageId ?? $"<{id}@mail.example.test>", [label], files ?? [], nested ?? []));
            _history.Add((++_historyId, id));
            return id;
        }
    }

    public IEnumerable<string> GmailMethods() => Requests.Where(r => r.Path.StartsWith("/gmail/", StringComparison.Ordinal)).Select(r => r.Method);

    // ---- handlers ------------------------------------------------------------------------------------

    private string Hid() { lock (_gate) return _historyId.ToString(System.Globalization.CultureInfo.InvariantCulture); }
    private int Count(string label = "INBOX") { lock (_gate) return _messages.Count(m => m.Labels.Contains(label)); }

    private readonly ConcurrentDictionary<string, bool> _tokens = new(StringComparer.Ordinal);

    private Reply Token(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> form)
    {
        string Token(string scope) { var t = "ya29." + Guid.NewGuid().ToString("N"); _tokens[t] = true; return t; }
        switch (form.GetValueOrDefault("grant_type").ToString())
        {
            case "urn:ietf:params:oauth:grant-type:jwt-bearer":
                return VerifyAssertion(form.GetValueOrDefault("assertion").ToString())
                    ? Json(new { access_token = Token("sa"), expires_in = 3600, token_type = "Bearer" })
                    : Json(new { error = "unauthorized_client", error_description = "Client is unauthorized to retrieve access tokens using this method." }, statusCode: 401);
            case "authorization_code":
                if (form.GetValueOrDefault("client_id") != ClientId || form.GetValueOrDefault("client_secret") != ClientSecret) return Json(new { error = "invalid_client" }, statusCode: 401);
                if (string.IsNullOrEmpty(form.GetValueOrDefault("code_verifier")) || form.GetValueOrDefault("redirect_uri") != "http://127.0.0.1") return Json(new { error = "invalid_grant" }, statusCode: 400);
                return form.GetValueOrDefault("code").ToString() switch
                {
                    GoodCode => Json(new { access_token = Token("code"), refresh_token = "1//good-refresh", expires_in = 3599, scope = GoogleTokenProvider.ReadOnlyScope }),
                    BroadCode => Json(new { access_token = Token("code"), refresh_token = "1//broad-refresh", expires_in = 3599, scope = "https://mail.google.com/" }),
                    NoScopeCode => Json(new { access_token = Token("code"), refresh_token = "1//noscope-refresh", expires_in = 3599 }),
                    _ => Json(new { error = "invalid_grant", error_description = "Bad Request" }, statusCode: 400),
                };
            case "refresh_token":
                if (form.GetValueOrDefault("client_id") != ClientId || form.GetValueOrDefault("client_secret") != ClientSecret) return Json(new { error = "invalid_client" }, statusCode: 401);
                return form.GetValueOrDefault("refresh_token").ToString() switch
                {
                    "1//good-refresh" => Json(new { access_token = Token("r"), expires_in = 3599, scope = GoogleTokenProvider.ReadOnlyScope + " openid" }),
                    "1//broad-refresh" => Json(new { access_token = Token("r"), expires_in = 3599, scope = "https://mail.google.com/ " + GoogleTokenProvider.ReadOnlyScope }),
                    "1//noscope-refresh" => Json(new { access_token = Token("r"), expires_in = 3599 }),
                    _ => Json(new { error = "invalid_grant", error_description = "Token has been expired or revoked." }, statusCode: 400),
                };
            default:
                return Json(new { error = "unsupported_grant_type" }, statusCode: 400);
        }
    }

    /// <summary>RS256 over header.claims with this fake's key; the service account, mailbox and read-only scope.</summary>
    private bool VerifyAssertion(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return false;
        if (!Key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromB64(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return false;
        using var claims = JsonDocument.Parse(FromB64(parts[1]));
        var c = claims.RootElement;
        return c.GetProperty("iss").GetString() == ServiceAccount
               && c.GetProperty("sub").GetString() == Mailbox
               && c.GetProperty("scope").GetString() == GoogleTokenProvider.ReadOnlyScope
               && c.GetProperty("aud").GetString() == Url + "/token";
    }

    private Reply List(string label, string maxResults, string pageToken)
    {
        var max = int.TryParse(maxResults, out var m) ? m : 100;
        var offset = int.TryParse(pageToken, out var o) ? o : 0;
        lock (_gate)
        {
            var all = _messages.Where(x => x.Labels.Contains(label)).OrderByDescending(x => x.Received).ToList();
            var page = all.Skip(offset).Take(max).Select(x => new { id = x.Id, threadId = x.Id }).ToList();
            var next = offset + max < all.Count ? (offset + max).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return Json(new { messages = page, nextPageToken = next, resultSizeEstimate = all.Count });
        }
    }

    private Reply History(string startHistoryId, string label, string maxResults, string pageToken)
    {
        if (HistoryExpired) return Json(new { error = new { code = 404, status = "NOT_FOUND", errors = new[] { new { reason = "notFound" } } } }, statusCode: 404);
        var start = long.Parse(startHistoryId, System.Globalization.CultureInfo.InvariantCulture);
        var max = int.TryParse(maxResults, out var m) ? m : 100;
        var offset = int.TryParse(pageToken, out var o) ? o : 0;
        lock (_gate)
        {
            var all = _history.Where(h => h.HistoryId > start)
                .Select(h => (h.HistoryId, Msg: _messages.Single(x => x.Id == h.MessageId)))
                .Where(h => h.Msg.Labels.Contains(label)).ToList();
            var page = all.Skip(offset).Take(max).Select(h => new
            {
                id = h.HistoryId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                messagesAdded = new[] { new { message = new { id = h.Msg.Id, labelIds = h.Msg.Labels } } },
            }).ToList();
            var next = offset + max < all.Count ? (offset + max).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return Json(new { history = page, nextPageToken = next, historyId = _historyId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        }
    }

    private Reply Get(string id)
    {
        Msg? msg;
        lock (_gate) msg = _messages.SingleOrDefault(x => x.Id == id);
        if (msg is null) return Json(new { error = new { code = 404, errors = new[] { new { reason = "notFound" } } } }, statusCode: 404);
        var parts = new List<object> { new { partId = "0", mimeType = "text/plain", filename = "", headers = Array.Empty<object>(), body = new { size = 20 } } };
        var n = 1;
        foreach (var f in msg.Files) parts.Add(FilePart((n++).ToString(System.Globalization.CultureInfo.InvariantCulture), f));
        if (msg.NestedFiles.Count > 0)
        {
            var inner = msg.NestedFiles.Select((f, i) => FilePart($"{n}.{i + 1}", f)).ToList();
            parts.Add(new
            {
                partId = (n++).ToString(System.Globalization.CultureInfo.InvariantCulture), mimeType = "message/rfc822", filename = "forwarded.eml",
                headers = new[] { new { name = "Content-Disposition", value = "attachment; filename=\"forwarded.eml\"" } },
                body = new { attachmentId = "ANGjdJ_eml", size = 5000 }, parts = inner,
            });
        }
        return Json(new
        {
            id = msg.Id,
            labelIds = msg.Labels,
            snippet = "Please find my CV attached &amp; thanks",
            internalDate = msg.Received.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            payload = new
            {
                partId = "", mimeType = "multipart/mixed", filename = "",
                headers = new[]
                {
                    new { name = "From", value = msg.From },
                    new { name = "Subject", value = msg.Subject },
                    new { name = "Message-ID", value = msg.MessageId },
                },
                body = new { size = 0 },
                parts,
            },
        });
    }

    /// <summary>Gmail's attachment ids change between reads: a fresh one each time.</summary>
    private static object FilePart(string partId, Part f) => new
    {
        partId, mimeType = f.MimeType, filename = f.Filename,
        headers = new[] { new { name = "Content-Disposition", value = (f.Inline ? "inline" : "attachment") + $"; filename=\"{f.Filename}\"" } },
        body = new { attachmentId = $"ANGjdJ{partId}_{Guid.NewGuid():N}", size = f.Data.Length },
    };

    private Reply Attachment(string id, string aid)
    {
        Msg? msg;
        lock (_gate) msg = _messages.SingleOrDefault(x => x.Id == id);
        var partId = aid.StartsWith("ANGjdJ", StringComparison.Ordinal) && aid.Contains('_') ? aid[6..aid.IndexOf('_')] : null;
        if (msg is null || partId is null) return Json(new { error = new { code = 404 } }, statusCode: 404);
        var dot = partId.IndexOf('.');
        Part? f = dot < 0
            ? msg.Files.ElementAtOrDefault(int.Parse(partId, System.Globalization.CultureInfo.InvariantCulture) - 1)
            : msg.NestedFiles.ElementAtOrDefault(int.Parse(partId[(dot + 1)..], System.Globalization.CultureInfo.InvariantCulture) - 1);
        return f is null
            ? Json(new { error = new { code = 404 } }, statusCode: 404)
            : Json(new { size = f.Data.Length, data = Convert.ToBase64String(f.Data).TrimEnd('=').Replace('+', '-').Replace('/', '_') });
    }

    private static byte[] FromB64(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }

    public ValueTask DisposeAsync()
    {
        _server.Stop();
        _server.Dispose();
        Key.Dispose();
        return ValueTask.CompletedTask;
    }
}
