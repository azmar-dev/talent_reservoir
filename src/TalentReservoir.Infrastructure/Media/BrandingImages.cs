using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Media;

/// <summary>
/// API side of branding images (ADR 0007): stores the uploaded bytes in quarantine and queues them for the
/// Worker. Never opens the bytes (CLAUDE.md rule 1). Tenant-scoped through the query filter.
/// </summary>
public sealed class BrandingImages(AppDbContext db, IObjectStore store, IIdGenerator ids, IClock clock, ICurrentRequest request, AuditLog audit)
{
    public async Task<MediaAsset> UploadAsync(MediaPurpose purpose, Stream body, string contentType, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await body.CopyToAsync(buffer, ct);
        if (buffer.Length == 0) throw new ArgumentException("The file is empty.");
        if (buffer.Length > MediaAsset.MaxUploadBytes) throw new ArgumentException("The file is larger than 5 MB.");

        var sha = SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        var asset = new MediaAsset
        {
            Id = ids.NewId(),
            Purpose = purpose,
            SourceSha256 = sha,
            SourceContentType = contentType,
            SourceSize = buffer.Length,
            CreatedBy = request.UserId,
            CreatedAt = clock.UtcNow,
            NextAttemptAt = clock.UtcNow,
        };
        // Content-addressed per org: an identical file is stored once (CLAUDE.md storage rule).
        var key = MediaAsset.QuarantineKey(request.OrgId ?? throw new InvalidOperationException("No org."), sha);
        if (!await store.ExistsAsync(Buckets.Quarantine, key, ct))
        {
            buffer.Position = 0;
            await store.PutAsync(Buckets.Quarantine, key, buffer, "application/octet-stream", ct);
        }

        // A newer upload replaces any still waiting for the same slot.
        await db.MediaAssets.Where(a => a.Purpose == purpose && a.Status == MediaStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, MediaStatus.Rejected).SetProperty(a => a.Error, "Replaced by a newer upload."), ct);
        db.MediaAssets.Add(asset);
        audit.Record(AuditActions.BrandingImageUploaded, "media_asset", asset.Id.ToString(),
            new { purpose = purpose.ToString(), size = asset.SourceSize, sha256 = Convert.ToHexStringLower(sha) });
        await db.SaveChangesAsync(ct);
        return asset;
    }

    public async Task RemoveAsync(MediaPurpose purpose, CancellationToken ct)
    {
        await db.MediaAssets.Where(a => a.Purpose == purpose && a.Status == MediaStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, MediaStatus.Rejected).SetProperty(a => a.Error, "Removed."), ct);
        var removed = await db.MediaAssets.Where(a => a.Purpose == purpose && a.Active)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Active, false), ct);
        await audit.RecordNowAsync(AuditActions.BrandingImageRemoved, "organization", request.OrgId?.ToString(),
            new { purpose = purpose.ToString(), deactivated = removed }, ct: ct);
    }

    /// <summary>The image shown for each purpose, and the latest upload when it is not that one (pending or rejected).</summary>
    public async Task<IReadOnlyList<BrandingImageState>> StatesAsync(CancellationToken ct)
    {
        var rows = await db.MediaAssets.AsNoTracking()
            .Where(a => a.Active || a.Status != MediaStatus.Ready)
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(ct);
        return Enum.GetValues<MediaPurpose>().Select(p =>
        {
            var active = rows.FirstOrDefault(a => a.Purpose == p && a.Active);
            var latest = rows.FirstOrDefault(a => a.Purpose == p && !a.Active && (active is null || a.CreatedAt > active.CreatedAt));
            return new BrandingImageState(p, active, latest);
        }).ToList();
    }

    public Task<List<MediaAsset>> ActiveAsync(CancellationToken ct) =>
        db.MediaAssets.AsNoTracking().Where(a => a.Active && a.Status == MediaStatus.Ready).ToListAsync(ct);

    /// <summary>Opens the clean PNG of an active asset, or null.</summary>
    public async Task<StoredObject?> OpenActiveAsync(Guid id, CancellationToken ct)
    {
        var asset = await db.MediaAssets.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == id && a.Active && a.Status == MediaStatus.Ready, ct);
        return asset?.ResultKey is null ? null : await store.OpenAsync(Buckets.Media, asset.ResultKey, ct);
    }
}

public sealed record BrandingImageState(MediaPurpose Purpose, MediaAsset? Active, MediaAsset? Latest);
