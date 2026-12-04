using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Candidates;

/// <summary>
/// Raw SQL for candidate resolution (allow-listed in SystemJobs; org_id always comes from the tenant context):
/// a per-org transaction lock, so two attachments of the same person never create two candidates at once, and the
/// candidate code sequence (like job codes, ADR 0008).
/// </summary>
public sealed class CandidateLocks(AppDbContext db, ITenantContext tenant)
{
    private const long Namespace = 0x5452_4341_4E44; // "TRCAND": keeps these locks apart from any other advisory lock

    public async Task LockOrgAsync(CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Take the candidate lock inside a transaction.");
        var key = Namespace ^ BitConverter.ToInt64(tenant.OrgId.ToByteArray(), 0);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", ct);
    }

    public async Task<int> NextCodeAsync(CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Allocate candidate codes inside the creating transaction.");
        var orgId = tenant.OrgId;
        var seq = await db.Database.SqlQuery<int>($"""
            INSERT INTO candidate_code_sequences (org_id, last_seq) VALUES ({orgId}, 1)
            ON CONFLICT (org_id) DO UPDATE SET last_seq = candidate_code_sequences.last_seq + 1
            RETURNING last_seq AS "Value"
            """).ToListAsync(ct);
        return seq.Single();
    }

    public static string CodeFor(int seq) => Candidate.FormatCode(seq);
}
