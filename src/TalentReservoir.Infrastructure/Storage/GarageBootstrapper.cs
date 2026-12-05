using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Storage;

/// <summary>
/// Idempotent one-shot setup of a single-node Garage through its admin API v2: assigns the node a
/// layout role, creates the buckets, imports the Worker's S3 key (from secrets) and grants it read/write, and imports
/// the API's narrower key (ADR 0018).
/// Run by the `migrate` command. Safe to re-run.
/// </summary>
public sealed partial class GarageBootstrapper(HttpClient http, TalentReservoirSettings settings, ILogger<GarageBootstrapper> logger)
{
    private const string Zone = "dc1";
    private const long DefaultCapacityBytes = 100L * 1024 * 1024 * 1024; // layout weight only; not a quota

    public async Task RunAsync(CancellationToken ct)
    {
        if (settings.GarageAdminUrl is null || settings.GarageAdminToken is null)
            throw new InvalidOperationException("TALENT_RESERVOIR_GARAGE_ADMIN_URL and _GARAGE_ADMIN_TOKEN(_FILE) are required for storage bootstrap.");
        if (settings.S3AccessKey is null || settings.S3SecretKey is null)
            throw new InvalidOperationException("TALENT_RESERVOIR_S3_ACCESS_KEY(_FILE) and _S3_SECRET_KEY(_FILE) are required for storage bootstrap.");

        http.BaseAddress = settings.GarageAdminUrl;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.GarageAdminToken);

        await EnsureLayoutAsync(ct);
        await EnsureKeyAsync(settings.S3AccessKey, settings.S3SecretKey, ct);
        foreach (var bucket in TalentReservoirSettings.Buckets)
        {
            var bucketId = await EnsureBucketAsync(bucket, ct);
            await PostAsync("/v2/AllowBucketKey", new
            {
                bucketId,
                accessKeyId = settings.S3AccessKey,
                permissions = new { read = true, write = true, owner = false },
            }, ct);
        }
        if (settings.S3ApiAccessKey is { } apiKey && settings.S3ApiSecretKey is { } apiSecret)
        {
            // The API's key: it serves sanitized PDFs (hot and archived) and images, and drops branding uploads into
            // media-uploads, but can never read an original attachment (rule 2) nor change what the Worker wrote.
            await EnsureKeyAsync(apiKey, apiSecret, ct, "talent-reservoir-api");
            foreach (var bucket in TalentReservoirSettings.Buckets)
            {
                var bucketId = await EnsureBucketAsync(bucket, ct);
                var (read, write) = ApiAccess(bucket);
                await PostAsync("/v2/DenyBucketKey", new { bucketId, accessKeyId = apiKey, permissions = new { read = !read, write = !write, owner = true } }, ct);
                await PostAsync("/v2/AllowBucketKey", new { bucketId, accessKeyId = apiKey, permissions = new { read, write, owner = false } }, ct);
            }
        }
        LogDone(logger, TalentReservoirSettings.Buckets.Length);
    }

    /// <summary>What the API's key may do per bucket (ADR 0018).</summary>
    public static (bool Read, bool Write) ApiAccess(string bucket) => bucket switch
    {
        "media-uploads" => (false, true),
        "cv-clean" or "cv-archive" or "media" => (true, false),
        _ => (false, false),
    };

    private async Task EnsureLayoutAsync(CancellationToken ct)
    {
        var layout = await GetAsync("/v2/GetClusterLayout", ct);
        if (layout.GetProperty("roles").GetArrayLength() > 0)
            return;

        var status = await GetAsync("/v2/GetClusterStatus", ct);
        var nodeId = status.GetProperty("nodes")[0].GetProperty("id").GetString()!;
        await PostAsync("/v2/UpdateClusterLayout", new
        {
            roles = new[] { new { id = nodeId, zone = Zone, capacity = DefaultCapacityBytes, tags = Array.Empty<string>() } },
        }, ct);
        var version = layout.GetProperty("version").GetInt64() + 1;
        await PostAsync("/v2/ApplyClusterLayout", new { version }, ct);
        LogLayout(logger, version);
    }

    private async Task EnsureKeyAsync(string accessKeyId, string secret, CancellationToken ct, string name = "talent-reservoir-app")
    {
        using var existing = await http.GetAsync(new Uri($"/v2/GetKeyInfo?id={Uri.EscapeDataString(accessKeyId)}", UriKind.Relative), ct);
        if (existing.IsSuccessStatusCode)
            return;
        await PostAsync("/v2/ImportKey", new { accessKeyId, secretAccessKey = secret, name }, ct);
    }

    private async Task<string> EnsureBucketAsync(string alias, CancellationToken ct)
    {
        using var existing = await http.GetAsync(new Uri($"/v2/GetBucketInfo?globalAlias={Uri.EscapeDataString(alias)}", UriKind.Relative), ct);
        if (existing.IsSuccessStatusCode)
            return (await existing.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        if (existing.StatusCode != HttpStatusCode.NotFound)
            await EnsureSuccessAsync(existing, "GetBucketInfo", ct);

        var created = await PostAsync("/v2/CreateBucket", new { globalAlias = alias }, ct);
        return created.GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        using var resp = await http.GetAsync(new Uri(path, UriKind.Relative), ct);
        await EnsureSuccessAsync(resp, path, ct);
        return await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private async Task<JsonElement> PostAsync(string path, object body, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync(new Uri(path, UriKind.Relative), body, ct);
        await EnsureSuccessAsync(resp, path, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

#pragma warning disable IDE0060 // ct kept for symmetry with the async call sites
    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, string what, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        // Status and endpoint only: upstream response text is not copied into exceptions or logs.
        await Task.CompletedTask;
        throw new InvalidOperationException($"Garage admin call {what} failed with HTTP {(int)resp.StatusCode}.");
    }
#pragma warning restore IDE0060

    [LoggerMessage(Level = LogLevel.Information, Message = "Garage layout applied (version {Version}).")]
    private static partial void LogLayout(ILogger logger, long version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Garage storage bootstrap complete: {BucketCount} buckets ready.")]
    private static partial void LogDone(ILogger logger, int bucketCount);
}
