using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// Worker system job (ADR 0002): claims due mail sources across orgs with a lease (SKIP LOCKED, safe with several
/// workers) and returns routing columns only. The pick is a MATERIALIZED CTE so the LIMIT is evaluated once
/// (an IN subquery can be re-run per row and claim more than asked, as found in the pipeline queue). Each claimed source is then handled under its own tenant.
/// </summary>
public sealed class MailSourceClaimer(AppDbContext db, IClock clock)
{
    public static readonly TimeSpan SyncLease = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan TestLease = TimeSpan.FromMinutes(2);

    public sealed record Claimed(Guid Id, Guid OrgId, DateTimeOffset? Lease);

    /// <summary>Enabled sources whose next poll is due.</summary>
    public Task<List<Claimed>> ClaimSyncsAsync(int max, CancellationToken ct)
    {
        var now = clock.UtcNow;
        return db.Database.SqlQuery<Claimed>($"""
            WITH picked AS MATERIALIZED (
                SELECT id FROM mail_sources
                WHERE enabled AND (next_sync_at IS NULL OR next_sync_at <= {now})
                  AND (sync_lease_until IS NULL OR sync_lease_until < {now})
                ORDER BY next_sync_at NULLS FIRST
                LIMIT {max}
                FOR UPDATE SKIP LOCKED)
            UPDATE mail_sources s SET sync_lease_until = {now + SyncLease}
            FROM picked WHERE s.id = picked.id
            RETURNING s.id, s.org_id, s.sync_lease_until AS lease
            """).ToListAsync(ct);
    }

    /// <summary>Sources with a connection test waiting (ADR 0003: the API cannot reach Graph itself).</summary>
    public Task<List<Claimed>> ClaimTestsAsync(int max, CancellationToken ct)
    {
        var now = clock.UtcNow;
        return db.Database.SqlQuery<Claimed>($"""
            WITH picked AS MATERIALIZED (
                SELECT id FROM mail_sources
                WHERE test_status = 'Pending' AND (test_lease_until IS NULL OR test_lease_until < {now})
                ORDER BY test_requested_at
                LIMIT {max}
                FOR UPDATE SKIP LOCKED)
            UPDATE mail_sources s SET test_lease_until = {now + TestLease}
            FROM picked WHERE s.id = picked.id
            RETURNING s.id, s.org_id, s.test_lease_until AS lease
            """).ToListAsync(ct);
    }
}
