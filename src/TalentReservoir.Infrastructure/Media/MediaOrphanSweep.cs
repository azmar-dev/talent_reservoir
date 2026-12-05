using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Media;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Media;

/// <summary>
/// Nightly, per org (review Branding L7): removes branding-image objects nothing can show any more. Upload sources
/// leave quarantine once their upload was processed or rejected; clean PNGs go once no active image uses them and
/// they were replaced or removed more than <see cref="KeepReplacedFor"/> ago. The rows stay (audit history).
/// </summary>
public sealed class MediaOrphanSweep(AppDbContext db, IObjectStore store, IClock clock)
{
    public static readonly TimeSpan KeepReplacedFor = TimeSpan.FromDays(30);

    /// <returns>How many objects were deleted (missing ones count too: deleting is idempotent).</returns>
    public async Task<int> RunAsync(Guid orgId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var assets = await db.MediaAssets.AsNoTracking()
            .Select(a => new { a.SourceSha256, a.Status, a.Active, a.ResultKey, a.CreatedAt, a.ProcessedAt }).ToListAsync(ct);
        var deleted = 0;

        var pendingSources = assets.Where(a => a.Status == MediaStatus.Pending).Select(a => Convert.ToHexStringLower(a.SourceSha256)).ToHashSet();
        foreach (var sha in assets.Where(a => a.Status != MediaStatus.Pending && (a.ProcessedAt ?? a.CreatedAt) < now.AddDays(-1))
                     .Select(a => Convert.ToHexStringLower(a.SourceSha256)).Distinct().Where(s => !pendingSources.Contains(s)))
        {
            var key = MediaAsset.QuarantineKey(orgId, Convert.FromHexString(sha));
            await store.DeleteAsync(Buckets.MediaUploads, key, ct);
            await store.DeleteAsync(Buckets.Quarantine, key, ct); // uploads made before media-uploads existed (P11)
            deleted++;
        }

        // Keys in use: active images, and anything replaced recently (a quick undo by re-uploading stays cheap).
        var inUse = assets.Where(a => a.ResultKey is not null && (a.Active || (a.ProcessedAt ?? a.CreatedAt) >= now - KeepReplacedFor))
            .Select(a => a.ResultKey!).ToHashSet(StringComparer.Ordinal);
        foreach (var key in assets.Where(a => a.ResultKey is not null && !a.Active).Select(a => a.ResultKey!).Distinct(StringComparer.Ordinal)
                     .Where(k => !inUse.Contains(k)))
        {
            await store.DeleteAsync(Buckets.Media, key, ct);
            deleted++;
        }
        return deleted;
    }
}
