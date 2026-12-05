using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// The Gmail API (doc 03 §1.2, ADR 0019). Read-only by construction: the only scope ever asked for is
/// <c>gmail.readonly</c>, and only GET requests are sent to Gmail (rule 6). The first sync lists the label's messages;
/// afterwards <c>users.history.list</c> continues from the stored <c>historyId</c>. Gmail delivers the message
/// structure as JSON, so nothing here parses MIME (rule 1).
/// </summary>
public sealed class GmailMailSource(HttpClient http, GoogleTokenProvider tokens, GoogleApiSettings settings) : IMailSource
{
    public const int PageSize = 100;

    /// <summary>Largest JSON response buffered from Gmail; an attachment comes base64 in JSON (Gmail's limit is 25 MB).</summary>
    /// <summary>Lists, history and message structure (no body data): small JSON (review A-M1).</summary>
    public const long MaxResponseBytes = 8L * 1024 * 1024;

    public const long MaxAttachmentBytes = 25L * 1024 * 1024;

    /// <summary>An attachment's JSON: base64url of at most <see cref="MaxAttachmentBytes"/>, plus a little.</summary>
    public const long MaxAttachmentResponseBytes = MaxAttachmentBytes / 3 * 4 + 64 * 1024;

    private const int MaxNestedDepth = 2;
    private const int MaxParts = 500;

    /// <summary>The message structure without body data: headers, file names, sizes and attachment ids.</summary>
    private const string StructureFields =
        "id,internalDate,snippet,labelIds,payload(partId,mimeType,filename,headers,body(attachmentId,size)," +
        "parts(partId,mimeType,filename,headers,body(attachmentId,size)," +
        "parts(partId,mimeType,filename,headers,body(attachmentId,size)," +
        "parts(partId,mimeType,filename,headers,body(attachmentId,size)," +
        "parts(partId,mimeType,filename,headers,body(attachmentId,size))))))";

    private static readonly HashSet<string> SystemLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "INBOX", "SPAM", "TRASH", "UNREAD", "STARRED", "IMPORTANT", "SENT", "DRAFT",
        "CATEGORY_PERSONAL", "CATEGORY_SOCIAL", "CATEGORY_PROMOTIONS", "CATEGORY_UPDATES", "CATEGORY_FORUMS",
    };

    public MailSourceKind Kind => MailSourceKind.Gmail;

    public async Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct)
    {
        var s = GmailSyncState.Parse(state);
        if (s.LabelId is null || s.Phase is null)
        {
            // A first sync: note where history stands now, then list the label. Mail that arrives while listing is
            // picked up by history afterwards (stored ones are skipped by the unique key).
            var profile = await GetJsonAsync(config, "users/me/profile", ct);
            var start = Str(profile["historyId"]) ?? throw new MailSourceException("Gmail returned no history position.");
            var label = await ResolveLabelAsync(config, ct);
            return new SyncBatch([], new GmailSyncState { LabelId = label, Phase = GmailSyncState.Listing, HistoryId = start }.ToJson(), HasMore: true);
        }

        var ids = new List<string>();
        var next = new GmailSyncState { LabelId = s.LabelId, Phase = s.Phase, HistoryId = s.HistoryId };
        if (s.Phase == GmailSyncState.Listing)
        {
            var page = await GetJsonAsync(config,
                $"users/me/messages?labelIds={Uri.EscapeDataString(s.LabelId)}&maxResults={PageSize}" + PageParam(s.PageToken), ct);
            ids.AddRange((page["messages"] as JsonArray ?? []).OfType<JsonObject>().Select(m => Str(m["id"])).OfType<string>());
            next.PageToken = Str(page["nextPageToken"]);
            if (next.PageToken is null) next.Phase = GmailSyncState.History; // listed; from now on, history
        }
        else
        {
            var resp = await SendAsync(config, Api(
                $"users/me/history?startHistoryId={Uri.EscapeDataString(s.HistoryId ?? "")}&labelId={Uri.EscapeDataString(s.LabelId)}" +
                $"&historyTypes=messageAdded&historyTypes=labelAdded&maxResults={PageSize}" + PageParam(s.PageToken)), ct);
            using (resp)
            {
                if (resp.StatusCode == HttpStatusCode.NotFound)
                {
                    // The history position expired (about a week): list the label again; stored mail is skipped.
                    return new SyncBatch([], new GmailSyncState().ToJson(), HasMore: true);
                }
                await EnsureSuccessAsync(resp, ct);
                var page = await ReadJsonAsync(resp, ct);
                foreach (var h in (page["history"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    foreach (var kind in new[] { "messagesAdded", "labelsAdded" })
                        foreach (var e in (h[kind] as JsonArray ?? []).OfType<JsonObject>())
                            if (e["message"] is JsonObject m && Str(m["id"]) is { } id
                                && (m["labelIds"] as JsonArray ?? []).Any(l => Str(l) == s.LabelId))
                                ids.Add(id);
                }
                next.PageToken = Str(page["nextPageToken"]);
                if (next.PageToken is null) next.HistoryId = Str(page["historyId"]) ?? s.HistoryId;
            }
        }

        var messages = new List<RemoteMessage>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (await GetStructureAsync(config, id, ct) is { } m && ToMessage(m) is { } message) messages.Add(message);
        }
        return new SyncBatch(messages, next.ToJson(), HasMore: next.PageToken is not null);
    }

    public async Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct)
    {
        var m = await GetStructureAsync(config, messageId, ct)
                ?? throw new MailSourceException("The message no longer exists in the mailbox.", permanent: true);
        return Attachments(m);
    }

    public async Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct)
    {
        // Our id is the part id: Gmail's own attachment ids change between reads, so the current one is looked up.
        var m = await GetStructureAsync(config, messageId, ct)
                ?? throw new MailSourceException("The message no longer exists in the mailbox.", permanent: true);
        var part = Parts(m["payload"] as JsonObject, 0).FirstOrDefault(p => Str(p.Part["partId"]) == attachmentId).Part
                   ?? throw new MailSourceException("The attachment no longer exists in the mailbox.", permanent: true);
        if (Long(part["body"]?["size"]) is { } size && size > MaxAttachmentBytes)
            throw new MailSourceException("The attachment is too large.", permanent: true);
        if (Str(part["body"]?["attachmentId"]) is not { } gmailId)
            throw new MailSourceException("The attachment has no content.", permanent: true);
        // Streamed under its own cap and decoded from the UTF-8 bytes: no strings, so one attachment costs about its
        // base64 size plus its own size in memory (review A-M1).
        using var resp = await SendAsync(config, Api($"users/me/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(gmailId)}"),
            ct, HttpCompletionOption.ResponseHeadersRead);
        await EnsureSuccessAsync(resp, ct);
        var json = await ReadCappedAsync(resp, MaxAttachmentResponseBytes, ct);
        var decoded = DecodeData(json);
        if (decoded is null || decoded.Length > MaxAttachmentBytes)
            throw new MailSourceException("The attachment has no usable content.", permanent: true);
        return new MemoryStream(decoded, writable: false);
    }

    private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage resp, long cap, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is { } length && length > cap)
            throw new MailSourceException("The attachment is too large.", permanent: true);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > cap) throw new MailSourceException("The attachment is too large.", permanent: true);
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>The top-level <c>data</c> field (base64url) of an attachment response, decoded; null when absent or invalid.</summary>
    internal static byte[]? DecodeData(byte[] json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 8 });
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1 || !reader.ValueTextEquals("data"u8)) continue;
                if (!reader.Read() || reader.TokenType != JsonTokenType.String || reader.ValueIsEscaped || reader.HasValueSequence) return null;
                var value = reader.ValueSpan;
                // Gmail pads base64url with '='; Base64Url accepts it unpadded only.
                while (value.Length > 0 && value[^1] == (byte)'=') value = value[..^1];
                return System.Buffers.Text.Base64Url.DecodeFromUtf8(value);
            }
            return null;
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Trades the code from an admin's Google consent for a refresh token (ADR 0019).</summary>
    public Task<string> ExchangeCodeAsync(MailCredentials credentials, string code, string verifier, CancellationToken ct) =>
        tokens.ExchangeCodeAsync(http, credentials, code, verifier, ct);

    public async Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct)
    {
        try
        {
            // More than read-only mail would let this credential change or send mail: refuse it (as Graph review M3).
            if (await tokens.ExtraScopesAsync(http, config, ct) is { Count: > 0 } extra)
                return new ConnectionTestResult(false,
                    $"The Google consent grants more than read-only mail ({string.Join(", ", extra)}). Remove the app's access in the Google account and connect again.");
            var profile = await GetJsonAsync(config, "users/me/profile", ct);
            var email = Str(profile["emailAddress"]);
            if (!string.Equals(email, config.Address, StringComparison.OrdinalIgnoreCase))
                return new ConnectionTestResult(false,
                    "The Google account that gave consent is not this source's mailbox. Connect again and choose the mailbox's account.");
            var label = await ResolveLabelAsync(config, ct);
            var info = await GetJsonAsync(config, $"users/me/labels/{Uri.EscapeDataString(label)}", ct);
            var count = Long(info["messagesTotal"]) ?? 0;
            return new ConnectionTestResult(true, $"Connected. The label holds {count} message(s).");
        }
        catch (MailSourceException e)
        {
            return new ConnectionTestResult(false, e.Message);
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private Uri Api(string relative) => new(settings.GmailBase, relative);

    private static string PageParam(string? token) => token is null ? "" : $"&pageToken={Uri.EscapeDataString(token)}";

    /// <summary>A system label (INBOX, …) or a user label found by its name.</summary>
    private async Task<string> ResolveLabelAsync(MailSourceConfig config, CancellationToken ct)
    {
        var folder = config.Folder.Trim();
        if (SystemLabels.Contains(folder)) return folder.ToUpperInvariant();
        var labels = await GetJsonAsync(config, "users/me/labels", ct);
        var match = (labels["labels"] as JsonArray ?? []).OfType<JsonObject>()
            .FirstOrDefault(l => string.Equals(Str(l["name"]), folder, StringComparison.OrdinalIgnoreCase));
        return Str(match?["id"]) ?? throw new MailSourceException($"The label \"{MailText.Clean(folder, 60)}\" was not found.", permanent: true);
    }

    /// <summary>A message's structure, or null when it was deleted meanwhile.</summary>
    private async Task<JsonObject?> GetStructureAsync(MailSourceConfig config, string id, CancellationToken ct)
    {
        using var resp = await SendAsync(config, Api(
            $"users/me/messages/{Uri.EscapeDataString(id)}?format=full&fields={Uri.EscapeDataString(StructureFields)}"), ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(resp, ct);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>One message's fields; a malformed item is skipped rather than failing the page (ADR 0009 H1).</summary>
    private static RemoteMessage? ToMessage(JsonObject m)
    {
        var id = Str(m["id"]);
        if (id is null || id.Length > MailMessage.MaxProviderIdLength) return null;
        if (!long.TryParse(Str(m["internalDate"]), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)) return null;
        DateTimeOffset received;
        try
        {
            received = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        var headers = Headers(m["payload"] as JsonObject);
        var (fromAddress, fromName) = ParseFrom(headers.GetValueOrDefault("from"));
        return new RemoteMessage(
            id,
            MailText.Clean(headers.GetValueOrDefault("message-id"), MailMessage.MaxInternetIdLength),
            received,
            MailText.Clean(fromAddress, MailMessage.MaxAddressLength),
            MailText.Clean(fromName, MailMessage.MaxNameLength),
            MailText.Clean(headers.GetValueOrDefault("subject"), MailMessage.MaxSubjectLength),
            MailText.Clean(WebUtility.HtmlDecode(Str(m["snippet"]) ?? ""), MailMessage.MaxSnippetLength),
            Attachments(m).Count > 0);
    }

    /// <summary>Files in the message, including those inside attached emails (depth ≤ 2).</summary>
    private static List<RemoteAttachment> Attachments(JsonObject m)
    {
        var result = new List<RemoteAttachment>();
        foreach (var (part, depth) in Parts(m["payload"] as JsonObject, 0))
        {
            var name = Str(part["filename"]);
            var mime = Str(part["mimeType"]);
            if (string.IsNullOrEmpty(name) || Str(part["partId"]) is not { } partId) continue;
            if (Str(part["body"]?["attachmentId"]) is null) continue;
            if (string.Equals(mime, "message/rfc822", StringComparison.OrdinalIgnoreCase)) continue; // its files are listed instead
            var disposition = Headers(part).GetValueOrDefault("content-disposition") ?? "";
            result.Add(new RemoteAttachment(
                partId,
                MailText.Clean(name, 255) ?? "attachment",
                mime is { Length: <= 255 } ? MailText.Clean(mime, 255) : null,
                Long(part["body"]?["size"]) ?? 0,
                disposition.TrimStart().StartsWith("inline", StringComparison.OrdinalIgnoreCase),
                depth > 0));
        }
        return result;
    }

    /// <summary>Every part, with how many attached emails deep it sits. Bounded in depth and count.</summary>
    private static IEnumerable<(JsonObject Part, int Depth)> Parts(JsonObject? root, int depth)
    {
        if (root is null) yield break;
        var stack = new Stack<(JsonObject, int, int)>();
        stack.Push((root, depth, 0));
        var seen = 0;
        while (stack.Count > 0)
        {
            var (part, d, level) = stack.Pop();
            if (++seen > MaxParts) throw new MailSourceException("The message has too many parts.", permanent: true);
            yield return (part, d);
            if (level > 12) continue;
            var nestedDepth = string.Equals(Str(part["mimeType"]), "message/rfc822", StringComparison.OrdinalIgnoreCase) ? d + 1 : d;
            if (nestedDepth > MaxNestedDepth) continue;
            foreach (var child in (part["parts"] as JsonArray ?? []).OfType<JsonObject>().Reverse())
                stack.Push((child, nestedDepth, level + 1));
        }
    }

    private static Dictionary<string, string> Headers(JsonObject? part)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in (part?["headers"] as JsonArray ?? []).OfType<JsonObject>())
            if (Str(h["name"]) is { } name && Str(h["value"]) is { } value) result.TryAdd(name, value);
        return result;
    }

    /// <summary>"Name &lt;address&gt;" or a bare address; anything unparsable gives no address.</summary>
    private static (string? Address, string? Name) ParseFrom(string? from)
    {
        if (string.IsNullOrWhiteSpace(from) || from.Length > 1000) return (null, null);
        return System.Net.Mail.MailAddress.TryCreate(from.Trim(), out var a)
            ? (a.Address, string.IsNullOrWhiteSpace(a.DisplayName) ? null : a.DisplayName)
            : (null, null);
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long? Long(JsonNode? n) => n is JsonValue v
        ? v.TryGetValue<long>(out var l) ? l : v.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null
        : null;

    private async Task<JsonObject> GetJsonAsync(MailSourceConfig config, string relative, CancellationToken ct)
    {
        using var resp = await SendAsync(config, Api(relative), ct);
        await EnsureSuccessAsync(resp, ct);
        return await ReadJsonAsync(resp, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(MailSourceConfig config, Uri url, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        // GET only (rule 6); the scope is read-only as well.
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetTokenAsync(http, config, ct));
        try
        {
            var resp = await http.SendAsync(req, completion, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) tokens.Forget(config);
            return resp;
        }
        catch (HttpRequestException e)
        {
            throw new MailSourceException("Gmail could not be reached (network error).", inner: e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new MailSourceException("Gmail did not answer in time.", inner: e);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        string? reason = null;
        try
        {
            var body = await resp.Content.ReadFromJsonAsync<JsonObject>(ct);
            var r = Str((body?["error"]?["errors"] as JsonArray)?.FirstOrDefault()?["reason"]) ?? Str(body?["error"]?["status"]);
            reason = r is { Length: <= 64 } && r.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.') ? r : null;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            // no JSON body
        }
        var status = (int)resp.StatusCode;
        var detail = reason is null ? $"{status}" : $"{status} {reason}";
        throw status switch
        {
            401 or 403 when reason is "rateLimitExceeded" or "userRateLimitExceeded" => new MailSourceException($"Gmail is throttling requests ({detail})."),
            401 or 403 => new MailSourceException($"Access to the mailbox was denied ({detail}). Check the Gmail API is enabled and the consent or delegation is in place.", permanent: true),
            404 => new MailSourceException($"The mailbox or label was not found ({detail}).", permanent: true),
            _ => new MailSourceException($"Gmail returned an error ({detail})."),
        };
    }

    private static async Task<JsonObject> ReadJsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            return await resp.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new MailSourceException("Gmail returned an empty response.");
        }
        catch (JsonException e)
        {
            throw new MailSourceException("Gmail returned a response that is not valid JSON.", inner: e);
        }
    }
}

/// <summary>Gmail sync position, stored in <c>mail_sources.sync_state</c>.</summary>
public sealed class GmailSyncState
{
    public const string Listing = "list";
    public const string History = "history";

    public string? LabelId { get; set; }

    /// <summary><see cref="Listing"/> the label once, then <see cref="History"/>.</summary>
    public string? Phase { get; set; }

    /// <summary>Where history continues from (while listing: the position noted before the listing began).</summary>
    public string? HistoryId { get; set; }

    public string? PageToken { get; set; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static GmailSyncState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new GmailSyncState();
        try
        {
            return JsonSerializer.Deserialize<GmailSyncState>(json, Json) ?? new GmailSyncState();
        }
        catch (JsonException)
        {
            return new GmailSyncState();
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}
