using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Search;

/// <summary>Meilisearch is unreachable or refused a request. Messages carry status and Meili's error code, never documents.</summary>
public sealed class MeiliException(string message, Exception? inner = null, string? taskErrorCode = null) : Exception(message, inner)
{
    /// <summary>Set when Meili accepted the request but the task failed (e.g. a rejected document), not when it was unreachable.</summary>
    public string? TaskErrorCode { get; } = taskErrorCode;
}

/// <summary>
/// The few Meilisearch calls the app needs (doc 05), over plain HTTP. The master key is a server secret: it goes in the
/// Authorization header and never reaches the browser. Writes return a task that <see cref="WaitAsync"/> follows.
/// </summary>
/// <summary>The API's search-only key (review M4). The uid is fixed (not organization-specific); Meili computes the key's
/// value as hex(HMAC-SHA256(key: master key, message: uid)).</summary>
public static class MeiliKeys
{
    public const string SearchKeyUid = "6e7f2a3c-5b1d-4c8e-9a0f-3d2b1c4e5f60";

    public static string Derive(string masterKey, string uid) =>
        Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(masterKey), Encoding.UTF8.GetBytes(uid))).ToLowerInvariant();
}

public sealed class MeiliClient(IHttpClientFactory factory, TalentReservoirSettings settings)
{
    public const string HttpClientName = "meili";
    public static readonly TimeSpan DefaultTaskTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Admin calls use the master key; searches use the search-only key when one is configured (the API).</summary>
    private HttpClient Http(bool search = false)
    {
        var http = factory.CreateClient(HttpClientName);
        http.BaseAddress = settings.MeiliUrl;
        var key = search ? settings.MeiliSearchKey ?? settings.MeiliKey : settings.MeiliKey;
        if (!string.IsNullOrEmpty(key))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }

    /// <summary>
    /// Ensures the API's search-only key exists (doc 05 §2, review M4): uid <see cref="MeiliKeys.SearchKeyUid"/>, action
    /// <c>search</c> on <c>candidates</c>. Meili derives its value from the uid and the master key, so the deployment can
    /// write the same value as a secret for the API without the API ever holding the master key.
    /// </summary>
    public async Task EnsureSearchKeyAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            using var http = Http();
            using var get = await http.GetAsync(new Uri($"keys/{MeiliKeys.SearchKeyUid}", UriKind.Relative), ct);
            if (get.IsSuccessStatusCode) return;
            if (get.StatusCode != HttpStatusCode.NotFound) await EnsureAsync(get, "get key", ct);
            var body = new JsonObject
            {
                ["uid"] = MeiliKeys.SearchKeyUid, ["name"] = "talent-reservoir-api-search", ["description"] = "API: search the candidates index only",
                ["actions"] = new JsonArray("search"), ["indexes"] = new JsonArray(SearchSchema.Index), ["expiresAt"] = null,
            };
            using var post = await http.PostAsync(new Uri("keys", UriKind.Relative), Body(body), ct);
            await EnsureAsync(post, "create key", ct);
        });
    }

    public Task<bool> IndexExistsAsync(string uid, CancellationToken ct) => RunAsync(async () =>
    {
        using var http = Http();
        using var resp = await http.GetAsync(new Uri($"indexes/{uid}", UriKind.Relative), ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return false;
        await EnsureAsync(resp, "get index", ct);
        return true;
    });

    /// <summary>Creates the index if absent (an "already exists" task failure is success).</summary>
    public async Task CreateIndexAsync(string uid, CancellationToken ct)
    {
        var task = await SendAsync(HttpMethod.Post, "indexes", new JsonObject { ["uid"] = uid, ["primaryKey"] = "id" }, ct);
        await WaitAsync(task, ct, allowCode: "index_already_exists");
    }

    public async Task DeleteIndexAsync(string uid, CancellationToken ct)
    {
        var task = await RunAsync(async () =>
        {
            using var http = Http();
            using var resp = await http.DeleteAsync(new Uri($"indexes/{uid}", UriKind.Relative), ct);
            return resp.StatusCode == HttpStatusCode.NotFound ? (long?)null : await TaskUidAsync(resp, "delete index", ct);
        });
        if (task is { } t) await WaitAsync(t, ct, allowCode: "index_not_found");
    }

    public Task<long> UpdateSettingsAsync(string uid, JsonObject settingsBody, CancellationToken ct) =>
        SendAsync(HttpMethod.Patch, $"indexes/{uid}/settings", settingsBody, ct);

    public Task<long> AddOrReplaceAsync(string uid, JsonArray documents, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"indexes/{uid}/documents?primaryKey=id", documents, ct);

    public Task<long> DeleteDocumentsAsync(string uid, IEnumerable<Guid> ids, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"indexes/{uid}/documents/delete-batch",
            new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i.ToString())!).ToArray()), ct);

    public Task<long> DeleteByFilterAsync(string uid, string filter, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"indexes/{uid}/documents/delete", new JsonObject { ["filter"] = filter }, ct);

    public Task<long> SwapAsync(string a, string b, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "swap-indexes", new JsonArray(new JsonObject { ["indexes"] = new JsonArray(a, b) }), ct);

    public Task<JsonElement> SearchAsync(string uid, JsonObject query, CancellationToken ct) => RunAsync(async () =>
    {
        using var http = Http(search: true);
        using var resp = await http.PostAsync(new Uri($"indexes/{uid}/search", UriKind.Relative), Body(query), ct);
        await EnsureAsync(resp, "search", ct);
        return await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
    });

    /// <summary>Follows a task until it ends; a failed task throws with Meili's error code (no document content).</summary>
    public async Task WaitAsync(long taskUid, CancellationToken ct, TimeSpan? timeout = null, string? allowCode = null)
    {
        await RunAsync(async () =>
        {
            await WaitCoreAsync(taskUid, timeout, allowCode, ct);
            return true;
        });
    }

    private async Task WaitCoreAsync(long taskUid, TimeSpan? timeout, string? allowCode, CancellationToken ct)
    {
        using var http = Http();
        var deadline = DateTimeOffset.UtcNow + (timeout ?? DefaultTaskTimeout);
        var delay = TimeSpan.FromMilliseconds(20);
        while (true)
        {
            using var resp = await http.GetAsync(new Uri($"tasks/{taskUid}", UriKind.Relative), ct);
            await EnsureAsync(resp, "task", ct);
            var task = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
            switch (task.GetProperty("status").GetString())
            {
                case "succeeded":
                    return;
                case "failed":
                case "canceled":
                    var code = task.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("code", out var c)
                        ? c.GetString() : null;
                    if (code is not null && code == allowCode) return;
                    throw new MeiliException($"Meilisearch task {taskUid} failed ({code ?? "unknown"}).", null, code ?? "unknown");
            }
            if (DateTimeOffset.UtcNow > deadline) throw new MeiliException($"Meilisearch task {taskUid} did not finish in time.");
            await Task.Delay(delay, ct);
            delay = TimeSpan.FromMilliseconds(Math.Min(250, delay.TotalMilliseconds * 2));
        }
    }

    private Task<long> SendAsync(HttpMethod method, string path, JsonNode body, CancellationToken ct) => RunAsync(async () =>
    {
        using var http = Http();
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = Body(body) };
        using var resp = await http.SendAsync(request, ct);
        return await TaskUidAsync(resp, path.Split('?')[0], ct);
    });

    /// <summary>Transport failures, timeouts and unreadable answers become <see cref="MeiliException"/> (503 to users, review L7).</summary>
    private static async Task<T> RunAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (HttpRequestException e)
        {
            throw new MeiliException("Meilisearch could not be reached.", e);
        }
        catch (TaskCanceledException e) when (e.InnerException is TimeoutException)
        {
            throw new MeiliException("Meilisearch did not answer in time.", e);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or KeyNotFoundException or InvalidOperationException)
        {
            throw new MeiliException("Meilisearch sent an unreadable answer.", e);
        }
    }

    private static Task<bool> RunAsync(Func<Task> call) => RunAsync(async () =>
    {
        await call();
        return true;
    });

    private static async Task<long> TaskUidAsync(HttpResponseMessage resp, string what, CancellationToken ct)
    {
        await EnsureAsync(resp, what, ct);
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return doc.GetProperty("taskUid").GetInt64();
    }

    private static StringContent Body(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static async Task EnsureAsync(HttpResponseMessage resp, string what, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        string? code = null;
        try
        {
            var error = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var c)) code = c.GetString();
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            // not a Meili error body
        }
        // Meili's message may quote the query or a document: only its code is kept.
        throw new MeiliException($"Meilisearch {what} failed: HTTP {(int)resp.StatusCode} ({code ?? "no code"}).");
    }
}
