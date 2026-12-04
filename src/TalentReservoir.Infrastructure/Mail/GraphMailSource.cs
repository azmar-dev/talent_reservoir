using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// Microsoft Graph (Exchange Online), doc 03 §1.1. Read-only by construction: only GET requests are sent to
/// Graph. Sync uses the folder's message delta query; the next/delta link is the stored state. Links are
/// followed only when they point at the configured Graph host.
/// </summary>
public sealed class GraphMailSource(HttpClient http, GraphTokenProvider tokens, GraphApiSettings settings) : IMailSource
{
    public const int PageSize = 100;

    /// <summary>Largest attachment taken from inside an attached email (its bytes come base64 in JSON).</summary>
    public const long MaxNestedAttachmentBytes = 25L * 1024 * 1024;

    /// <summary>Largest attached email that is expanded to list the files inside it.</summary>
    public const long MaxItemAttachmentBytes = 30L * 1024 * 1024;

    /// <summary>Largest JSON response buffered from Graph (review M1).</summary>
    public const long MaxResponseBytes = 64L * 1024 * 1024;

    private const int MaxItemDepth = 2;
    private const int MaxAttachmentPages = 20;
    private const string Select = "id,internetMessageId,subject,from,receivedDateTime,hasAttachments,bodyPreview";

    private static readonly HashSet<string> WellKnownFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "inbox", "archive", "junkemail", "deleteditems", "sentitems", "drafts",
    };

    public MailSourceKind Kind => MailSourceKind.Graph;

    public async Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct)
    {
        var s = GraphSyncState.Parse(state);
        s.FolderId ??= await ResolveFolderAsync(config, ct);
        Uri url;
        if ((s.NextLink ?? s.DeltaLink) is { } link)
        {
            url = new Uri(link);
            if (!settings.IsGraphUrl(url))
                throw new MailSourceException("The stored sync position points outside Microsoft Graph; resync the source.", permanent: true);
        }
        else
        {
            url = Api($"users/{Address(config)}/mailFolders/{Uri.EscapeDataString(s.FolderId)}/messages/delta?$select={Select}");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Prefer", $"odata.maxpagesize={PageSize}");
        req.Headers.Add("Prefer", "IdType=\"ImmutableId\""); // ids survive moves between folders
        using var resp = await SendAsync(config, req, HttpCompletionOption.ResponseContentRead, ct);
        if (resp.StatusCode == HttpStatusCode.Gone)
        {
            // The delta token expired: enumerate the folder again. Messages already stored are skipped by the
            // unique (source, provider id) key, so nothing is duplicated.
            return new SyncBatch([], new GraphSyncState { FolderId = s.FolderId }.ToJson(), HasMore: true);
        }
        await EnsureSuccessAsync(resp, ct);

        var page = await ReadJsonAsync(resp, ct);
        var messages = new List<RemoteMessage>();
        if (page["value"] is JsonArray items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                if (item.ContainsKey("@removed")) continue; // moved or deleted in the mailbox; we keep our copy
                if (ToMessage(item) is { } m) messages.Add(m);
            }
        }

        var next = new GraphSyncState { FolderId = s.FolderId };
        if (Str(page["@odata.nextLink"]) is { } nextLink)
        {
            next.NextLink = CheckedLink(nextLink);
            next.DeltaLink = s.DeltaLink;
        }
        else if (Str(page["@odata.deltaLink"]) is { } deltaLink)
        {
            next.DeltaLink = CheckedLink(deltaLink);
        }
        else
        {
            throw new MailSourceException("Microsoft Graph returned a page without a next or delta link.");
        }
        return new SyncBatch(messages, next.ToJson(), HasMore: next.NextLink is not null);
    }

    public async Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct)
    {
        var result = new List<RemoteAttachment>();
        var url = Api($"users/{Address(config)}/messages/{Uri.EscapeDataString(messageId)}/attachments?$select=id,name,contentType,size,isInline");
        for (var pageNo = 0; ; pageNo++)
        {
            if (pageNo >= MaxAttachmentPages) throw new MailSourceException("The message has too many attachments.", permanent: true);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await SendAsync(config, req, HttpCompletionOption.ResponseContentRead, ct);
            await EnsureSuccessAsync(resp, ct);
            var page = await ReadJsonAsync(resp, ct);
            foreach (var a in (page["value"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var type = Str(a["@odata.type"]);
                var id = Str(a["id"]);
                if (id is null) continue;
                if (type == "#microsoft.graph.fileAttachment")
                {
                    result.Add(ToAttachment(a, AttachmentPath.Encode([id]), nested: false));
                }
                else if (type == "#microsoft.graph.itemAttachment")
                {
                    // A forwarded email inside the email: its file attachments count as this message's (depth ≤ 2).
                    // Expanding returns the nested files' bytes as base64, so a huge one is not expanded (review M1).
                    if (Long(a["size"]) is not { } size || size > MaxItemAttachmentBytes)
                        throw new MailSourceException("An attached email is too large to unpack.", permanent: true);
                    var item = await ExpandItemAsync(config, messageId, id, ct);
                    CollectNested(item, [id], depth: 1, result);
                }
                // referenceAttachment (a cloud link): never followed automatically (doc 03 §1.4).
            }
            if (Str(page["@odata.nextLink"]) is not { } nextLink) break;
            url = new Uri(CheckedLink(nextLink));
        }
        return result;
    }

    public async Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct)
    {
        var path = AttachmentPath.Decode(attachmentId);
        if (path.Count == 1)
        {
            // Streamed: works for files over 3 MB, which never come inline in JSON.
            var url = Api($"users/{Address(config)}/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(path[0])}/$value");
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            var resp = await SendAsync(config, req, HttpCompletionOption.ResponseHeadersRead, ct);
            try
            {
                await EnsureSuccessAsync(resp, ct);
                return new ResponseStream(await resp.Content.ReadAsStreamAsync(ct), resp, req);
            }
            catch
            {
                resp.Dispose();
                req.Dispose();
                throw;
            }
        }

        var node = await ExpandItemAsync(config, messageId, path[0], ct);
        for (var i = 1; i < path.Count; i++)
        {
            var match = (node?["item"]?["attachments"] as JsonArray ?? []).OfType<JsonObject>()
                .FirstOrDefault(a => Str(a["id"]) == path[i]);
            node = match ?? throw new MailSourceException("The attachment no longer exists in the mailbox.", permanent: true);
        }
        if (Long(node?["size"]) is not { } nestedSize || nestedSize > MaxNestedAttachmentBytes)
            throw new MailSourceException("The attachment inside the attached email is too large.", permanent: true);
        if (Str(node?["contentBytes"]) is not { } b64 || b64.Length > MaxNestedAttachmentBytes / 3 * 4 + 8)
            throw new MailSourceException("The attachment inside the attached email has no usable content.", permanent: true);
        try
        {
            return new MemoryStream(Convert.FromBase64String(b64), writable: false);
        }
        catch (FormatException e)
        {
            throw new MailSourceException("The attachment inside the attached email has no usable content.", permanent: true, inner: e);
        }
    }

    public async Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct)
    {
        try
        {
            // A tenant-wide Entra grant would let this credential read every mailbox: refuse it (review M3).
            var token = await tokens.GetTokenAsync(http, config, ct);
            if (GraphTokenProvider.TenantWideMailRoles(token) is { Count: > 0 } roles)
                return new ConnectionTestResult(false,
                    $"The app has tenant-wide mail permissions in Microsoft Entra ID ({string.Join(", ", roles)}), so it can read every mailbox. " +
                    "Remove them and use RBAC for Applications instead (deploy/README-graph.md).");
            var folderId = await ResolveFolderAsync(config, ct);
            using var req = new HttpRequestMessage(HttpMethod.Get,
                Api($"users/{Address(config)}/mailFolders/{Uri.EscapeDataString(folderId)}?$select=displayName,totalItemCount"));
            using var resp = await SendAsync(config, req, HttpCompletionOption.ResponseContentRead, ct);
            await EnsureSuccessAsync(resp, ct);
            var folder = await ReadJsonAsync(resp, ct);
            var count = Long(folder["totalItemCount"]) ?? 0;
            return new ConnectionTestResult(true, $"Connected. The folder holds {count} message(s).");
        }
        catch (MailSourceException e)
        {
            return new ConnectionTestResult(false, e.Message);
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private Uri Api(string relative) => new(settings.GraphBase, relative);

    private static string Address(MailSourceConfig config) => Uri.EscapeDataString(config.Address);

    private string CheckedLink(string link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var u) && settings.IsGraphUrl(u)
            ? link
            : throw new MailSourceException("Microsoft Graph returned a link to another host; it was not followed.", permanent: true);

    /// <summary>A well-known folder name, or a top-level / Inbox sub-folder found by its display name.</summary>
    private async Task<string> ResolveFolderAsync(MailSourceConfig config, CancellationToken ct)
    {
        var folder = config.Folder.Trim();
        if (WellKnownFolders.Contains(folder)) return folder.ToLowerInvariant();
        var filter = Uri.EscapeDataString($"displayName eq '{folder.Replace("'", "''", StringComparison.Ordinal)}'");
        foreach (var parent in new[] { "mailFolders", "mailFolders/inbox/childFolders" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Api($"users/{Address(config)}/{parent}?$filter={filter}&$select=id,displayName"));
            using var resp = await SendAsync(config, req, HttpCompletionOption.ResponseContentRead, ct);
            await EnsureSuccessAsync(resp, ct);
            var page = await ReadJsonAsync(resp, ct);
            if (Str((page["value"] as JsonArray)?.FirstOrDefault()?["id"]) is { } id) return id;
        }
        throw new MailSourceException($"The folder \"{Truncate(folder, 60)}\" was not found (top level or under Inbox).", permanent: true);
    }

    private async Task<JsonObject?> ExpandItemAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Api(
            $"users/{Address(config)}/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(attachmentId)}?$expand=microsoft.graph.itemattachment/item"));
        using var resp = await SendAsync(config, req, HttpCompletionOption.ResponseContentRead, ct);
        await EnsureSuccessAsync(resp, ct);
        return await ReadJsonAsync(resp, ct);
    }

    private static void CollectNested(JsonObject? itemAttachment, List<string> path, int depth, List<RemoteAttachment> result)
    {
        foreach (var a in (itemAttachment?["item"]?["attachments"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Str(a["id"]) is not { } id) continue;
            var type = Str(a["@odata.type"]);
            List<string> here = [.. path, id];
            if (type == "#microsoft.graph.fileAttachment") result.Add(ToAttachment(a, AttachmentPath.Encode(here), nested: true));
            else if (type == "#microsoft.graph.itemAttachment" && depth < MaxItemDepth) CollectNested(a, here, depth + 1, result);
        }
    }

    private static RemoteAttachment ToAttachment(JsonObject a, string id, bool nested) => new(
        id,
        MailText.Clean(Str(a["name"]), 255) ?? "attachment",
        Str(a["contentType"]) is { Length: <= 255 } ct ? MailText.Clean(ct, 255) : null,
        Long(a["size"]) ?? 0,
        Bool(a["isInline"]) ?? false,
        nested);

    /// <summary>One message's fields; a malformed item is skipped rather than failing the page (review H1).</summary>
    private static RemoteMessage? ToMessage(JsonObject m)
    {
        var id = Str(m["id"]);
        if (id is null || id.Length > MailMessage.MaxProviderIdLength) return null;
        if (Str(m["receivedDateTime"]) is not { } received || !DateTimeOffset.TryParse(received, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var receivedAt)) return null;
        var from = m["from"] as JsonObject;
        var email = from?["emailAddress"] as JsonObject;
        return new RemoteMessage(
            id,
            MailText.Clean(Str(m["internetMessageId"]), MailMessage.MaxInternetIdLength),
            receivedAt,
            MailText.Clean(Str(email?["address"]), MailMessage.MaxAddressLength),
            MailText.Clean(Str(email?["name"]), MailMessage.MaxNameLength),
            MailText.Clean(Str(m["subject"]), MailMessage.MaxSubjectLength),
            MailText.Clean(Str(m["bodyPreview"]), MailMessage.MaxSnippetLength),
            Bool(m["hasAttachments"]) ?? false);
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static long? Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;
    private static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static string Truncate(string s, int max) => MailText.Clean(s, max) ?? "";

    private async Task<HttpResponseMessage> SendAsync(MailSourceConfig config, HttpRequestMessage req, HttpCompletionOption completion, CancellationToken ct)
    {
        if (req.Method != HttpMethod.Get) throw new InvalidOperationException("Mail access is read-only (rule 6).");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetTokenAsync(http, config, ct));
        try
        {
            var resp = await http.SendAsync(req, completion, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) tokens.Forget(config);
            return resp;
        }
        catch (HttpRequestException e)
        {
            throw new MailSourceException("Microsoft Graph could not be reached (network error).", inner: e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new MailSourceException("Microsoft Graph did not answer in time.", inner: e);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        string? code = null;
        try
        {
            var body = await resp.Content.ReadFromJsonAsync<JsonObject>(ct);
            code = body?["error"]?["code"]?.GetValue<string>() is { Length: <= 64 } c && c.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.') ? c : null;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            // no JSON body
        }
        var status = (int)resp.StatusCode;
        var detail = code is null ? $"{status}" : $"{status} {code}";
        throw status switch
        {
            401 or 403 => new MailSourceException(
                $"Access to the mailbox was denied ({detail}). Check the app's Application Mail.Read role assignment for this mailbox.", permanent: true),
            404 => new MailSourceException($"The mailbox or folder was not found ({detail}).", permanent: true),
            _ => new MailSourceException($"Microsoft Graph returned an error ({detail})."),
        };
    }

    private static async Task<JsonObject> ReadJsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            return await resp.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new MailSourceException("Microsoft Graph returned an empty response.");
        }
        catch (JsonException e)
        {
            throw new MailSourceException("Microsoft Graph returned a response that is not valid JSON.", inner: e);
        }
    }

    /// <summary>Keeps the response alive while the caller reads the stream.</summary>
    private sealed class ResponseStream(Stream inner, HttpResponseMessage response, HttpRequestMessage request) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
                request.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>Graph sync position, stored in <c>mail_sources.sync_state</c>.</summary>
public sealed class GraphSyncState
{
    public string? FolderId { get; set; }
    public string? DeltaLink { get; set; }
    public string? NextLink { get; set; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static GraphSyncState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new GraphSyncState();
        try
        {
            return JsonSerializer.Deserialize<GraphSyncState>(json, Json) ?? new GraphSyncState();
        }
        catch (JsonException)
        {
            return new GraphSyncState();
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

/// <summary>Attachment ids for nested attachments: the outer item attachment id, then the nested ids.</summary>
public static class AttachmentPath
{
    private const char Separator = '|';

    public static string Encode(IReadOnlyList<string> ids) => string.Join(Separator, ids);

    public static IReadOnlyList<string> Decode(string id)
    {
        var parts = id.Split(Separator);
        if (parts.Length is < 1 or > 3 || parts.Any(string.IsNullOrEmpty))
            throw new MailSourceException("The attachment id is not valid.", permanent: true);
        return parts;
    }
}
