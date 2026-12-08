using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Pipeline;

/// <summary>
/// The pipeline_jobs queue (doc 01 §3, doc 02 §Pipeline). Raw SQL is allow-listed in SystemJobs: claiming runs
/// across orgs and returns routing columns only (ADR 0002); enqueueing takes org_id from the tenant context.
/// </summary>
public sealed class PipelineScheduler(AppDbContext db, ITenantContext tenant, IIdGenerator ids, IClock clock)
{
    /// <summary>A Running job whose worker has not finished within this time is claimed again (crash recovery).</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    public sealed record Claimed(Guid Id, Guid OrgId, string Kind, Guid EntityId, int Attempts, DateTimeOffset LockedAt);

    /// <summary>
    /// Claims due jobs of one kind, live mail before backlog (FOR UPDATE SKIP LOCKED: safe with several workers).
    /// Backlog-priority jobs of the held stages are claimed only for orgs whose backlog import is Running (ADR 0015).
    /// </summary>
    // The selection is a MATERIALIZED CTE: as an `IN (subquery LIMIT n FOR UPDATE SKIP LOCKED)` Postgres may re-run the
    // subquery when a row changes under it (EvalPlanQual) and claim more than n jobs.
    public Task<List<Claimed>> ClaimAsync(string kind, int max, string workerId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var stale = now - Lease;
        if (PipelineKinds.BacklogHeld.Contains(kind))
            return db.Database.SqlQuery<Claimed>($"""
                WITH picked AS MATERIALIZED (
                    SELECT id FROM pipeline_jobs j
                    WHERE kind = {kind}
                      AND ((status = 'Pending' AND run_after <= {now}) OR (status = 'Running' AND locked_at < {stale}))
                      AND (priority = {PipelinePriority.Live}
                           OR EXISTS (SELECT 1 FROM backlog_imports b WHERE b.org_id = j.org_id AND b.status = 'Running'))
                    ORDER BY priority, run_after
                    LIMIT {max}
                    FOR UPDATE SKIP LOCKED)
                UPDATE pipeline_jobs p SET status = 'Running', locked_by = {workerId}, locked_at = {now}, attempts = p.attempts + 1
                FROM picked WHERE p.id = picked.id
                RETURNING p.id, p.org_id, p.kind, p.entity_id, p.attempts, p.locked_at
                """).ToListAsync(ct);
        return db.Database.SqlQuery<Claimed>($"""
            WITH picked AS MATERIALIZED (
                SELECT id FROM pipeline_jobs
                WHERE kind = {kind}
                  AND ((status = 'Pending' AND run_after <= {now}) OR (status = 'Running' AND locked_at < {stale}))
                ORDER BY priority, run_after
                LIMIT {max}
                FOR UPDATE SKIP LOCKED)
            UPDATE pipeline_jobs p SET status = 'Running', locked_by = {workerId}, locked_at = {now}, attempts = p.attempts + 1
            FROM picked WHERE p.id = picked.id
            RETURNING p.id, p.org_id, p.kind, p.entity_id, p.attempts, p.locked_at
            """).ToListAsync(ct);
    }

    /// <summary>
    /// Queues a stage for an entity of the current org, inside the caller's transaction if there is one. A job of the
    /// same kind already pending or running for the entity makes this a no-op (rule 10).
    /// </summary>
    public Task EnqueueAsync(string kind, Guid entityId, short priority, CancellationToken ct, TimeSpan? delay = null)
    {
        if (!PipelineKinds.All.Contains(kind)) throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown pipeline job kind.");
        var now = clock.UtcNow;
        var runAfter = now + (delay ?? TimeSpan.Zero);
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO pipeline_jobs (id, org_id, kind, entity_id, priority, status, attempts, run_after, created_at)
            VALUES ({ids.NewId()}, {tenant.OrgId}, {kind}, {entityId}, {priority}, 'Pending', 0, {runAfter}, {now})
            ON CONFLICT (kind, entity_id) WHERE status IN ('Pending', 'Running') DO NOTHING
            """, ct);
    }

    /// <summary>
    /// Queues the job, or brings a waiting one forward to now: for work that was told to wait for something that has
    /// just happened (a sibling attachment settled, ADR 0027). A running job is left alone.
    /// </summary>
    public Task WakeAsync(string kind, Guid entityId, short priority, CancellationToken ct)
    {
        if (!PipelineKinds.All.Contains(kind)) throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown pipeline job kind.");
        var now = clock.UtcNow;
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO pipeline_jobs (id, org_id, kind, entity_id, priority, status, attempts, run_after, created_at)
            VALUES ({ids.NewId()}, {tenant.OrgId}, {kind}, {entityId}, {priority}, 'Pending', 0, {now}, {now})
            ON CONFLICT (kind, entity_id) WHERE status IN ('Pending', 'Running')
            DO UPDATE SET run_after = LEAST(pipeline_jobs.run_after, EXCLUDED.run_after) WHERE pipeline_jobs.status = 'Pending'
            """, ct);
    }

    public static string WorkerId() =>
        string.Create(CultureInfo.InvariantCulture, $"{Environment.MachineName}:{Environment.ProcessId}");
}
