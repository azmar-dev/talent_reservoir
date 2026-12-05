using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Files;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Files;

public enum ArchiveOutcome { Archived, AlreadyDone, Missing }

/// <summary>
/// Where a stored file's bytes are, by tier (doc 03 §8): originals in cv-quarantine, sanitized PDFs in cv-clean,
/// old files zstd-compressed in cv-archive (bytes that serve as a sanitized PDF) or cv-archive-originals (everything
/// else, which the API's key cannot read). Reads are transparent: callers get the original bytes whatever the tier.
/// Moves bytes only (rule 1); the codec is ours and the result is checked against the file's SHA-256.
/// </summary>
public sealed class FileStorage(AppDbContext db, IObjectStore store, IClock clock)
{
    /// <summary>The hot buckets a file's bytes can be in: its own tier's first, then the other (a sanitized PDF can
    /// arrive again as an original: identical bytes, one row).</summary>
    private static string[] HotBuckets(StoredFile f) =>
        f.Tier == StorageTier.Clean ? [Buckets.Clean, Buckets.Quarantine] : [Buckets.Quarantine, Buckets.Clean];

    public static string ArchiveKey(StoredFile f) => StoredFile.KeyFor(f.OrgId, f.Sha256) + ArchiveCodec.Suffix;

    /// <summary>
    /// A sanitized PDF's bytes for streaming to a user, or null when they are gone (purged or missing). Reads cv-clean
    /// and the archive only: the API's storage key has no read access to cv-quarantine (rule 2, ADR 0018).
    /// </summary>
    public async Task<StoredObject?> OpenAsync(StoredFile file, string contentType, CancellationToken ct)
    {
        if (file.Tier == StorageTier.Purged) return null;
        var key = StoredFile.KeyFor(file.OrgId, file.Sha256);
        if (file.Tier != StorageTier.Archive && await store.OpenAsync(Buckets.Clean, key, ct) is { } hot)
            return hot with { ContentType = contentType };
        // Archived, or archived a moment ago (the hot copy goes before the row changes): decompress. Only the PDF
        // archive: a key for an original would be denied, and the API never needs one.
        var bytes = await ReadArchiveAsync(file, [Buckets.Archive], ct);
        return bytes is null ? null : new StoredObject(new MemoryStream(bytes, writable: false), contentType, bytes.LongLength);
    }

    /// <summary>All of a file's bytes (for the Worker), or null when they are gone.</summary>
    public async Task<byte[]?> ReadAllAsync(StoredFile file, CancellationToken ct)
    {
        if (file.Tier == StorageTier.Purged) return null;
        var key = StoredFile.KeyFor(file.OrgId, file.Sha256);
        if (file.Tier != StorageTier.Archive)
            foreach (var bucket in HotBuckets(file))
                if (await store.ExistsAsync(bucket, key, ct)) return await store.ReadAllAsync(bucket, key, file.SizeBytes, ct);
        return await ReadArchiveAsync(file, ArchiveBuckets, ct);
    }

    private static readonly string[] ArchiveBuckets = [Buckets.Archive, Buckets.ArchiveOriginals];

    private async Task<byte[]?> ReadArchiveAsync(StoredFile file, string[] buckets, CancellationToken ct)
    {
        var key = ArchiveKey(file);
        string? found = null;
        foreach (var bucket in buckets)
            if (await store.ExistsAsync(bucket, key, ct)) { found = bucket; break; }
        if (found is null) return null;
        var packed = await store.ReadAllAsync(found, key, file.SizeBytes + 1024 * 1024, ct);
        var bytes = ArchiveCodec.Decompress(packed, file.SizeBytes);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(file.Sha256))
            throw new InvalidDataException("The archived file does not match its hash."); // never serve damaged bytes
        return bytes;
    }

    /// <summary>
    /// Compresses into the archive, checks it by reading it back, removes the hot copies, then records the tier.
    /// Safe to re-run at any step: a missing hot copy with a good archive copy just finishes the move.
    /// </summary>
    public async Task<ArchiveOutcome> ArchiveAsync(StoredFile file, CancellationToken ct)
    {
        if (file.Tier is StorageTier.Archive or StorageTier.Purged) return ArchiveOutcome.AlreadyDone;
        var key = StoredFile.KeyFor(file.OrgId, file.Sha256);
        var archiveKey = ArchiveKey(file);
        // Bytes that some CV shows as its sanitized PDF stay readable by the API; all other bytes are originals.
        var sha = file.Sha256;
        var archive = await db.CvDocuments.AnyAsync(d => d.SanitizedPdfSha256 == sha, ct) ? Buckets.Archive : Buckets.ArchiveOriginals;

        byte[]? original = null;
        foreach (var bucket in HotBuckets(file))
            if (await store.ExistsAsync(bucket, key, ct))
            {
                original = await store.ReadAllAsync(bucket, key, file.SizeBytes, ct);
                break;
            }

        long packedSize;
        if (original is not null)
        {
            if (!SHA256.HashData(original).AsSpan().SequenceEqual(file.Sha256))
                throw new InvalidDataException("The stored file does not match its hash.");
            var packed = ArchiveCodec.Compress(original);
            using (var body = new MemoryStream(packed, writable: false))
                await store.PutAsync(archive, archiveKey, body, "application/zstd", ct);
            packedSize = packed.LongLength;
        }
        else if (await store.ExistsAsync(archive, archiveKey, ct))
        {
            packedSize = (await store.ReadAllAsync(archive, archiveKey, file.SizeBytes + 1024 * 1024, ct)).LongLength;
        }
        else
        {
            return ArchiveOutcome.Missing;
        }

        // Verify what is really stored, not what we meant to store (doc 03 §8).
        if (await ReadArchiveAsync(file, [archive], ct) is null) throw new InvalidDataException("The archive copy could not be read back.");

        foreach (var bucket in HotBuckets(file)) await store.DeleteAsync(bucket, key, ct);
        file.Tier = StorageTier.Archive;
        file.ObjectKey = archiveKey;
        file.ArchivedAt = clock.UtcNow;
        file.CompressedSizeBytes = packedSize;
        await db.SaveChangesAsync(ct);
        return ArchiveOutcome.Archived;
    }

    /// <summary>Removes the bytes from every bucket and marks the row Purged; every database row stays (rule 13).</summary>
    public async Task PurgeAsync(StoredFile file, CancellationToken ct)
    {
        await DeleteBytesAsync(file.OrgId, file.Sha256, ct); // first: a failure leaves the row as it was, and a re-run deletes again
        file.Tier = StorageTier.Purged;
        file.ObjectKey = null;
        file.PurgedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Deletes a file's bytes from every bucket (purge, erase). Missing objects are fine.</summary>
    public async Task DeleteBytesAsync(Guid orgId, byte[] sha256, CancellationToken ct)
    {
        var key = StoredFile.KeyFor(orgId, sha256);
        await store.DeleteAsync(Buckets.Quarantine, key, ct);
        await store.DeleteAsync(Buckets.Clean, key, ct);
        await store.DeleteAsync(Buckets.Archive, key + ArchiveCodec.Suffix, ct);
        await store.DeleteAsync(Buckets.ArchiveOriginals, key + ArchiveCodec.Suffix, ct);
    }

    /// <summary>
    /// The same bytes arrived again after their file was purged: they are back in a hot bucket, so the row is too.
    /// (An archived file keeps its archive copy; callers do not store a second hot copy of it.)
    /// </summary>
    public static void Rehydrated(StoredFile file, StorageTier hotTier, string key)
    {
        if (file.Tier != StorageTier.Purged) return;
        file.Tier = hotTier;
        file.ObjectKey = key;
        file.PurgedAt = null;
    }

    /// <summary>Whether the bytes still need storing in a hot bucket for this row (no row, or the row was purged).</summary>
    public static bool NeedsHotCopy(StoredFile? file) => file is null || file.Tier == StorageTier.Purged;

    public Task<StoredFile?> FindAsync(byte[] sha256, CancellationToken ct) => db.StoredFiles.SingleOrDefaultAsync(f => f.Sha256 == sha256, ct);
}
