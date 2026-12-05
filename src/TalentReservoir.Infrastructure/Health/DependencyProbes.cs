using System.Net.Http.Json;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using nClam;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Health;

/// <summary>Postgres, reached with the app role.</summary>
public sealed class PostgresHealthCheck(AppDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Count();
            return pending == 0
                ? HealthCheckResult.Healthy("Connected; schema up to date.")
                : HealthCheckResult.Unhealthy($"Connected, but {pending} migration(s) pending. Run `migrate`.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Cannot connect.", ex);
        }
    }
}

public sealed class MeilisearchHealthCheck(IHttpClientFactory http, TalentReservoirSettings settings) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = http.CreateClient(nameof(MeilisearchHealthCheck));
            var doc = await client.GetFromJsonAsync<JsonElement>(new Uri(settings.MeiliUrl, "/health"), cancellationToken);
            var status = doc.TryGetProperty("status", out var s) ? s.GetString() : null;
            return status == "available"
                ? HealthCheckResult.Healthy("Available.")
                : HealthCheckResult.Unhealthy($"Status: {status ?? "unknown"}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Unreachable.", ex);
        }
    }
}

public sealed class ObjectStorageHealthCheck(IAmazonS3 s3) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var missing = new List<string>();
        var readable = 0;
        try
        {
            foreach (var bucket in TalentReservoirSettings.Buckets)
            {
                try
                {
                    await s3.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = bucket }, cancellationToken);
                    readable++;
                }
                catch (AmazonS3Exception e) when (string.Equals(e.ErrorCode, "AccessDenied", StringComparison.Ordinal))
                {
                    // The bucket exists; this service's key just may not read it (the API and the originals, ADR 0018).
                    // Only AccessDenied: a wrong key or signature (InvalidAccessKeyId, SignatureDoesNotMatch) is a failure.
                }
                catch (AmazonS3Exception)
                {
                    missing.Add(bucket);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Unreachable.", ex);
        }
        if (readable == 0) return HealthCheckResult.Unhealthy("The storage key was refused for every bucket: check the S3 key secrets.");
        return missing.Count == 0
            ? HealthCheckResult.Healthy($"All {TalentReservoirSettings.Buckets.Length} buckets reachable.")
            : HealthCheckResult.Unhealthy($"Buckets not reachable: {string.Join(", ", missing)}. Run `migrate` (storage bootstrap).");
    }
}

/// <summary>Probes run by the Worker (ADR 0004): the API is not on the sandbox network.</summary>
public sealed class SandboxProbes(IHttpClientFactory http, TalentReservoirSettings settings)
{
    public async Task<HealthCheckResult> ClamdAsync(CancellationToken ct)
    {
        try
        {
            var client = new ClamClient(settings.Clamd.Host, settings.Clamd.Port);
            var ok = await client.PingAsync(ct);
            if (!ok) return HealthCheckResult.Unhealthy("No PONG.");
            var version = await client.GetVersionAsync(ct);
            return HealthCheckResult.Healthy(version.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Unreachable (it can take a few minutes after first start while signatures download).", ex);
        }
    }

    public async Task<HealthCheckResult> ExtractorAsync(CancellationToken ct)
    {
        try
        {
            using var client = http.CreateClient(nameof(SandboxProbes));
            using var resp = await client.GetAsync(new Uri(settings.ExtractorUrl, "/health"), ct);
            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
            var status = doc.TryGetProperty("status", out var s) ? s.GetString() : null;
            return resp.IsSuccessStatusCode && status == "ok"
                ? HealthCheckResult.Healthy("OK (LibreOffice and Tesseract present).")
                : HealthCheckResult.Unhealthy($"Status: {status ?? ((int)resp.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Unreachable.", ex);
        }
    }
}
