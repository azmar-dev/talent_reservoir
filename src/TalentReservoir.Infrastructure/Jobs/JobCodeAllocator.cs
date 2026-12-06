using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Jobs;

/// <summary>
/// Issues the next job sequence number for the current org and a year. The upsert locks the org's sequence
/// row until the surrounding transaction ends, so concurrent creations get consecutive, unique numbers and
/// a rolled-back creation gives its number back (ADR 0008). Raw SQL: allow-listed, filters by org itself.
/// </summary>
public sealed class JobCodeAllocator(AppDbContext db, ITenantContext tenant)
{
    public async Task<int> NextAsync(string prefix, int year, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Allocate job codes inside the transaction that creates the job.");
        var orgId = tenant.OrgId;
        // Never below a number already issued under this prefix: jobs made before per-prefix counters (ADR 0026), or
        // under a prefix the group used earlier, have no counter row of their own.
        var seq = await db.Database.SqlQuery<int>($"""
            INSERT INTO job_code_sequences (org_id, prefix, year, last_seq)
            VALUES ({orgId}, {prefix}, {year},
                    1 + COALESCE((SELECT max(code_seq) FROM jobs WHERE org_id = {orgId} AND code_prefix = {prefix} AND code_year = {year}), 0))
            ON CONFLICT (org_id, prefix, year) DO UPDATE SET last_seq = GREATEST(job_code_sequences.last_seq + 1, EXCLUDED.last_seq)
            RETURNING last_seq AS "Value"
            """).ToListAsync(ct);
        var next = seq.Single();
        if (next > JobCode.MaxSeq) throw new InvalidOperationException("No job codes left for this year.");
        return next;
    }
}
