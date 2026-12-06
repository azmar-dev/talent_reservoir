using Microsoft.EntityFrameworkCore;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Jobs;

/// <summary>
/// Serializes one person's "Write with AI" requests (ADR 0024, review M2): the pending check, the hourly count and the
/// insert run under a transaction lock keyed by the user, so parallel requests cannot all pass the limit.
/// Raw SQL, allow-listed in SystemJobs: it takes a lock only and touches no rows.
/// </summary>
public static class JobTextDraftLock
{
    private const long Namespace = 0x5452_4A54_4458; // "TRJTDX": keeps these locks apart from any other advisory lock

    public static async Task LockUserAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Take the draft lock inside a transaction.");
        var key = Namespace ^ BitConverter.ToInt64(userId.ToByteArray(), 0);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", ct);
    }
}
