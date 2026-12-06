using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Media;

/// <summary>
/// Worker: claims pending media_assets across orgs (routing columns only, ADR 0002) and hands each to a
/// tenant-scoped <see cref="MediaAssetHandler"/>. Safe with several workers (SKIP LOCKED + lease).
/// </summary>
public sealed class MediaAssetProcessor(AppDbContext db, IServiceScopeFactory scopes, IClock clock)
{
    /// <summary>Small batches so every item finishes well inside its lease (extractor timeout 60 s, review L3).</summary>
    public const int BatchSize = 3;
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private sealed record Claimed(Guid Id, Guid OrgId);

    /// <returns>How many assets were attempted.</returns>
    public async Task<int> ProcessDueAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        // Raw SQL (allow-listed in SystemJobs): claims across orgs, returns only id and org_id.
        var claimed = await db.Database.SqlQuery<Claimed>($"""
            WITH picked AS MATERIALIZED (
                SELECT id FROM media_assets
                WHERE status = 'Pending' AND next_attempt_at <= {now}
                ORDER BY next_attempt_at
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED)
            UPDATE media_assets m SET next_attempt_at = {now + Lease}, attempts = m.attempts + 1
            FROM picked WHERE m.id = picked.id
            RETURNING m.id, m.org_id
            """).ToListAsync(ct);

        foreach (var item in claimed)
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(item.OrgId);
            await scope.ServiceProvider.GetRequiredService<MediaAssetHandler>().ProcessAsync(item.Id, ct);
        }
        return claimed.Count;
    }
}

/// <summary>Scan with ClamAV, re-encode in the extractor, store the clean PNG, then make it the active image.</summary>
public sealed partial class MediaAssetHandler(
    AppDbContext db, IObjectStore store, IVirusScanner scanner, IImageNormalizer normalizer, IClock clock, AuditLog audit,
    ILogger<MediaAssetHandler> logger)
{
    public async Task ProcessAsync(Guid id, CancellationToken ct)
    {
        var asset = await db.MediaAssets.SingleOrDefaultAsync(a => a.Id == id && a.Status == MediaStatus.Pending, ct);
        if (asset is null) return; // replaced or removed meanwhile
        if (asset.Attempts > MediaAsset.MaxAttempts)
        {
            // Claimed again and again without finishing (e.g. the Worker crashed while processing it).
            await RejectAsync(asset, "Processing failed. Try uploading again later.", new { error = "attempts_exhausted" }, ct);
            return;
        }

        try
        {
            // Uploads made before the media-uploads bucket existed (P11) wait in cv-quarantine.
            var sourceKey = MediaAsset.QuarantineKey(asset.OrgId, asset.SourceSha256);
            var sourceBucket = await store.ExistsAsync(Buckets.MediaUploads, sourceKey, ct) ? Buckets.MediaUploads : Buckets.Quarantine;
            var bytes = await store.ReadAllAsync(sourceBucket, sourceKey, MediaAsset.MaxUploadBytes, ct);
            if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(asset.SourceSha256))
                throw new InvalidOperationException("Quarantined bytes do not match their hash.");

            var verdict = await scanner.ScanAsync(bytes, ct); // fails closed: an exception retries, never skips the scan
            if (!verdict.Clean)
            {
                await RejectAsync(asset, "The file was flagged by the virus scanner.", new { signature = verdict.Signature }, ct);
                Log.Infected(logger, asset.Id, verdict.Signature ?? "?");
                return;
            }

            NormalizedImage image;
            try
            {
                image = await normalizer.NormalizeAsync(bytes, asset.Purpose == MediaPurpose.Icon ? "icon" : "logo", ct);
            }
            catch (ImageRejectedException e)
            {
                await RejectAsync(asset, e.Message, null, ct);
                return;
            }

            var sha = SHA256.HashData(image.Png);
            var key = MediaAsset.ResultKeyFor(asset.OrgId, sha);
            if (!await store.ExistsAsync(Buckets.Media, key, ct))
            {
                using var png = new MemoryStream(image.Png, writable: false);
                await store.PutAsync(Buckets.Media, key, png, "image/png", ct);
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await MediaSlotLock.AcquireAsync(db, asset.OrgId, asset.CompanyId, asset.Purpose, ct);
            // The old image stops being shown first (unique index: one active image per slot), then this one
            // becomes active only if it is still pending (not replaced while we worked); otherwise roll back.
            await db.MediaAssets.Where(a => a.Purpose == asset.Purpose && a.CompanyId == asset.CompanyId && a.Active && a.Id != asset.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Active, false), ct);
            var now = clock.UtcNow;
            var won = await db.MediaAssets.Where(a => a.Id == asset.Id && a.Status == MediaStatus.Pending)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(a => a.Status, MediaStatus.Ready)
                    .SetProperty(a => a.Active, true)
                    .SetProperty(a => a.ResultKey, key)
                    .SetProperty(a => a.ResultSha256, sha)
                    .SetProperty(a => a.Width, image.Width)
                    .SetProperty(a => a.Height, image.Height)
                    .SetProperty(a => a.Error, (string?)null)
                    .SetProperty(a => a.ProcessedAt, now), ct);
            if (won == 0)
            {
                await tx.RollbackAsync(ct);
                return;
            }
            audit.Record(AuditActions.BrandingImageReady, "media_asset", asset.Id.ToString(),
                new { purpose = asset.Purpose.ToString(), image.Width, image.Height }, userId: null, orgId: asset.OrgId);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            Log.Ready(logger, asset.Id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the lease brings it back
        }
        catch (Exception e)
        {
            db.ChangeTracker.Clear();
            var row = await db.MediaAssets.SingleAsync(a => a.Id == id, CancellationToken.None);
            if (row.Status != MediaStatus.Pending) return;
            if (row.Attempts >= MediaAsset.MaxAttempts) // attempts are counted when claimed
            {
                await RejectAsync(row, "Processing failed. Try uploading again later.", new { error = e.GetType().Name }, CancellationToken.None);
                Log.GaveUp(logger, id, e.GetType().Name);
            }
            else
            {
                row.NextAttemptAt = clock.UtcNow + TimeSpan.FromMinutes(Math.Pow(2, row.Attempts));
                await db.SaveChangesAsync(CancellationToken.None);
                Log.Retry(logger, id, row.Attempts, e.GetType().Name);
            }
        }
    }

    private async Task RejectAsync(MediaAsset asset, string reason, object? details, CancellationToken ct)
    {
        asset.Status = MediaStatus.Rejected;
        asset.Error = reason;
        asset.ProcessedAt = clock.UtcNow;
        audit.Record(AuditActions.BrandingImageRejected, "media_asset", asset.Id.ToString(),
            new { purpose = asset.Purpose.ToString(), reason, details }, userId: null, orgId: asset.OrgId);
        await db.SaveChangesAsync(ct);
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Branding image {AssetId} is ready.")]
        public static partial void Ready(ILogger logger, Guid assetId);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Branding image {AssetId} flagged by ClamAV ({Signature}); rejected. Its bytes stay in quarantine and are never served.")]
        public static partial void Infected(ILogger logger, Guid assetId, string signature);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Branding image {AssetId} attempt {Attempt} failed ({Error}). Will retry.")]
        public static partial void Retry(ILogger logger, Guid assetId, int attempt, string error);

        [LoggerMessage(Level = LogLevel.Error, Message = "Branding image {AssetId} failed for good ({Error}).")]
        public static partial void GaveUp(ILogger logger, Guid assetId, string error);
    }
}

/// <summary>
/// Serializes changes to one org's image slot (upload, remove, activation) with a transaction-scoped Postgres
/// advisory lock, so the newest upload always wins and the "one active image" index is never contended.
/// </summary>
public static class MediaSlotLock
{
    /// <summary>A slot is a purpose of the group's images or of one company's (ADR 0026).</summary>
    public static async Task AcquireAsync(AppDbContext db, Guid orgId, Guid? companyId, MediaPurpose purpose, CancellationToken ct)
    {
        var key = companyId is { } c ? $"media_slot:{orgId:N}:{c:N}:{purpose}" : $"media_slot:{orgId:N}:{purpose}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }
}
