using Microsoft.EntityFrameworkCore;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Jobs;

/// <summary>
/// Job access belongs to an active Hiring manager. When a user stops being one (role change, deactivation)
/// their grants are removed, so they don't silently come back later (Phase 2 review M1).
/// Call inside the transaction that makes the change.
/// </summary>
public static class JobAccessCleanup
{
    public static async Task<int> RevokeForUserAsync(AppDbContext db, AuditLog audit, Guid userId, string reason, CancellationToken ct)
    {
        var jobs = await db.UserJobAccess.Where(a => a.UserId == userId).Select(a => a.JobId).ToListAsync(ct);
        if (jobs.Count == 0) return 0;
        await db.UserJobAccess.Where(a => a.UserId == userId).ExecuteDeleteAsync(ct);
        audit.Record(AuditActions.JobAccessRevoked, "user", userId.ToString(), new { reason, jobs });
        return jobs.Count;
    }
}
