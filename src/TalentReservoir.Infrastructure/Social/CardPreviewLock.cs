using Microsoft.EntityFrameworkCore;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Social;

/// <summary>
/// Serializes one Admin's card preview requests (ADR 0025): the hourly count, replacing older previews and the insert
/// run under a transaction lock keyed by the user. Raw SQL, allow-listed in SystemJobs: it takes a lock only.
/// </summary>
public static class CardPreviewLock
{
    private const long Namespace = 0x5452_4350_5658; // "TRCPVX": apart from every other advisory lock

    public static async Task LockUserAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Take the preview lock inside a transaction.");
        var key = Namespace ^ BitConverter.ToInt64(userId.ToByteArray(), 0);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", ct);
    }
}
