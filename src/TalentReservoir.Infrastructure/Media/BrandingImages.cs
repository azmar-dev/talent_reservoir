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
    /// <param name="companyId">A company's image (ADR 0026), or null for the group's.</param>
    public async Task<MediaAsset> UploadAsync(MediaPurpose purpose, Stream body, string contentType, CancellationToken ct, Guid? companyId = null)
    {
        // Capped read whatever the server's request-size limit is (review L1).
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > MediaAsset.MaxUploadBytes) throw new ArgumentException("The file is larger than 5 MB.");
            buffer.Write(chunk, 0, n);
        }
        if (buffer.Length == 0) throw new ArgumentException("The file is empty.");

        var sha = SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        var asset = new MediaAsset
        {
            Id = ids.NewId(),
            Purpose = purpose,
            CompanyId = companyId,
            SourceSha256 = sha,
            SourceContentType = contentType,
            SourceSize = buffer.Length,
            CreatedBy = request.UserId,
            CreatedAt = clock.UtcNow,
            NextAttemptAt = clock.UtcNow,
        };
        // Content-addressed per org: an identical file is stored once (CLAUDE.md storage rule).
        var key = MediaAsset.QuarantineKey(request.OrgId ?? throw new InvalidOperationException("No org."), sha);
        // Written unconditionally (same key, same bytes): the API's storage key may write media-uploads but not read it.
        buffer.Position = 0;
        await store.PutAsync(Buckets.MediaUploads, key, buffer, "application/octet-stream", ct);

        // A newer upload replaces any still waiting for the same slot. The slot lock serializes this with other
        // uploads, removals and the Worker's activation, so the newest upload always wins (review M3).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await MediaSlotLock.AcquireAsync(db, asset.OrgId == Guid.Empty ? request.OrgId!.Value : asset.OrgId, companyId, purpose, ct);
        await RejectPendingAsync(purpose, companyId, "Replaced by a newer upload.", ct);
        asset.CreatedAt = asset.NextAttemptAt = clock.UtcNow; // order of acceptance under the lock = "newest"
        db.MediaAssets.Add(asset);
        audit.Record(AuditActions.BrandingImageUploaded, "media_asset", asset.Id.ToString(),
            new { purpose = purpose.ToString(), companyId, size = asset.SourceSize, sha256 = Convert.ToHexStringLower(sha) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return asset;
    }

    public async Task RemoveAsync(MediaPurpose purpose, CancellationToken ct, Guid? companyId = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await MediaSlotLock.AcquireAsync(db, request.OrgId!.Value, companyId, purpose, ct);
        await RejectPendingAsync(purpose, companyId, "Removed.", ct);
        var active = await db.MediaAssets.Where(a => a.Purpose == purpose && a.CompanyId == companyId && a.Active).Select(a => a.Id).ToListAsync(ct);
        await db.MediaAssets.Where(a => active.Contains(a.Id)).ExecuteUpdateAsync(u => u.SetProperty(a => a.Active, false), ct);
        foreach (var id in active)
            audit.Record(AuditActions.BrandingImageRemoved, "media_asset", id.ToString(), new { purpose = purpose.ToString(), companyId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Rejects uploads still waiting for this slot, auditing each one. Call inside the slot lock.</summary>
    private async Task RejectPendingAsync(MediaPurpose purpose, Guid? companyId, string reason, CancellationToken ct)
    {
        var pending = await db.MediaAssets.Where(a => a.Purpose == purpose && a.CompanyId == companyId && a.Status == MediaStatus.Pending).Select(a => a.Id).ToListAsync(ct);
        if (pending.Count == 0) return;
        await db.MediaAssets.Where(a => pending.Contains(a.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, MediaStatus.Rejected).SetProperty(a => a.Error, reason), ct);
        foreach (var id in pending)
            audit.Record(AuditActions.BrandingImageRejected, "media_asset", id.ToString(), new { purpose = purpose.ToString(), reason });
    }

    /// <summary>The image shown for each purpose, and the latest upload when it is not that one (pending or rejected).</summary>
    public async Task<IReadOnlyList<BrandingImageState>> StatesAsync(CancellationToken ct, Guid? companyId = null)
    {
        var rows = await db.MediaAssets.AsNoTracking()
            .Where(a => a.CompanyId == companyId && (a.Active || a.Status != MediaStatus.Ready))
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(ct);
        return Enum.GetValues<MediaPurpose>().Select(p =>
        {
            var active = rows.FirstOrDefault(a => a.Purpose == p && a.Active);
            var latest = rows.FirstOrDefault(a => a.Purpose == p && !a.Active && (active is null || a.CreatedAt > active.CreatedAt));
            return new BrandingImageState(p, active, latest);
        }).ToList();
    }

    /// <summary>The shown images of the group (null) or of one company: the app's own look uses the group's only.</summary>
    public Task<List<MediaAsset>> ActiveAsync(CancellationToken ct, Guid? companyId = null) =>
        db.MediaAssets.AsNoTracking().Where(a => a.CompanyId == companyId && a.Active && a.Status == MediaStatus.Ready).ToListAsync(ct);

    /// <summary>Opens the clean PNG of an active asset, or null.</summary>
    public async Task<StoredObject?> OpenActiveAsync(Guid id, CancellationToken ct)
    {
        var asset = await db.MediaAssets.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == id && a.Active && a.Status == MediaStatus.Ready, ct);
        return asset?.ResultKey is null ? null : await store.OpenAsync(Buckets.Media, asset.ResultKey, ct);
    }
}

public sealed record BrandingImageState(MediaPurpose Purpose, MediaAsset? Active, MediaAsset? Latest);
