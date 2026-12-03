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
    public async Task<int> NextAsync(int year, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Allocate job codes inside the transaction that creates the job.");
        var orgId = tenant.OrgId;
        var seq = await db.Database.SqlQuery<int>($"""
            INSERT INTO job_code_sequences (org_id, year, last_seq) VALUES ({orgId}, {year}, 1)
            ON CONFLICT (org_id, year) DO UPDATE SET last_seq = job_code_sequences.last_seq + 1
            RETURNING last_seq AS "Value"
            """).ToListAsync(ct);
        var next = seq.Single();
        if (next > JobCode.MaxSeq) throw new InvalidOperationException("No job codes left for this year.");
        return next;
    }
}
