using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Files;

/// <summary>
/// Nightly, per org (security review P11 M4): deletes CV-file objects that no <c>stored_files</c> row accounts for.
/// Bytes are written before their row is committed (a stage, the lifecycle archive), so a stage that failed after its
/// write (for example because the candidate was erased meanwhile) can leave bytes nothing points to, which backups
/// would then keep.
/// <list type="bullet">
/// <item>Only objects older than <see cref="Grace"/> go, so a write still in flight is never touched. An object without
/// a timestamp counts as new.</item>
/// <item>Each candidate is checked against the database again right before its delete, because a stage that finds the
/// object present skips its own write and only adds the row (re-review L-A).</item>
/// <item>If the orphans are more than <see cref="MaxShare"/> of what was listed (and more than <see cref="MinLimit"/>),
/// nothing is deleted: that looks like a database that lost rows (an older dump restored next to newer files), not
/// like failed stages (re-review L-B). The warning names counts only.</item>
/// </list>
/// </summary>
public sealed partial class FileOrphanSweep(AppDbContext db, IObjectStore store, IClock clock, AuditLog audit, ILogger<FileOrphanSweep> logger)
{
    public static readonly TimeSpan Grace = TimeSpan.FromDays(1);
    public const double MaxShare = 0.01;
    public const int MinLimit = 100;

    private static readonly string[] CvBuckets = [Buckets.Quarantine, Buckets.Clean, Buckets.Archive, Buckets.ArchiveOriginals];

    /// <returns>How many objects were deleted.</returns>
    public async Task<int> RunAsync(Guid orgId, CancellationToken ct)
    {
        // Rows with bytes (any tier but Purged). A purged row's bytes are gone by definition, so any left are orphans.
        var known = (await db.StoredFiles.AsNoTracking().Where(f => f.Tier != StorageTier.Purged).Select(f => f.Sha256).ToListAsync(ct))
            .Select(Convert.ToHexStringLower).ToHashSet(StringComparer.Ordinal);
        var prefix = StoredFile.KeyFor(orgId, new byte[32]);
        prefix = prefix[..(prefix.IndexOf("/sha256/", StringComparison.Ordinal) + "/sha256/".Length)];
        var cutoff = clock.UtcNow - Grace;
        var listed = 0;
        var orphans = new List<(string Bucket, string Key, string Hash)>();
        foreach (var bucket in CvBuckets)
        {
            await foreach (var o in store.ListAsync(bucket, prefix, ct))
            {
                listed++;
                if (o.LastModified == DateTimeOffset.MinValue || o.LastModified > cutoff) continue;
                var name = o.Key[(o.Key.LastIndexOf('/') + 1)..];
                if (name.EndsWith(ArchiveCodec.Suffix, StringComparison.Ordinal)) name = name[..^ArchiveCodec.Suffix.Length];
                // Keys that are not ours are left alone: this only removes what it can prove is an orphan CV file.
                if (name.Length != 64 || !name.All(char.IsAsciiHexDigitLower)) continue;
                if (!known.Contains(name)) orphans.Add((bucket, o.Key, name));
            }
        }
        if (orphans.Count == 0) return 0;
        if (orphans.Count > Math.Max(MinLimit, listed * MaxShare))
        {
            Log.TooMany(logger, orgId, orphans.Count, listed);
            return 0;
        }

        var deleted = 0;
        foreach (var (bucket, key, hash) in orphans)
        {
            var sha = Convert.FromHexString(hash);
            if (await db.StoredFiles.AsNoTracking().AnyAsync(f => f.Sha256 == sha && f.Tier != StorageTier.Purged, ct)) continue;
            await store.DeleteAsync(bucket, key, ct);
            deleted++;
        }
        if (deleted > 0)
        {
            Log.Removed(logger, orgId, deleted);
            await audit.RecordNowAsync(AuditActions.FilesOrphansRemoved, "organization", orgId.ToString(), new { deleted }, ct: ct);
        }
        return deleted;
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Org {OrgId}: {Orphans} of {Listed} CV objects have no stored_files row; " +
            "that is too many to be failed stages, so none were deleted. Check that the database is complete (runbook).")]
        public static partial void TooMany(ILogger logger, Guid orgId, int orphans, int listed);

        [LoggerMessage(Level = LogLevel.Information, Message = "Org {OrgId}: removed {Deleted} CV objects that no stored_files row accounts for.")]
        public static partial void Removed(ILogger logger, Guid orgId, int deleted);
    }
}
