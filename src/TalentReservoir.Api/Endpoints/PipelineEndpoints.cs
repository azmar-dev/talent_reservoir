using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Admin → Pipeline (doc 08 /admin/pipeline, doc 01 §3): stage counters, failures with retry, rejected files and
/// infected-file alerts. Reads and requeues only: the stages themselves run in the Worker (ADR 0003). No file is
/// ever served from here.
/// </summary>
public static class PipelineEndpoints
{
    public const int PageSize = 50;
    public const int MaxBulkRetry = 500;

    public static IEndpointRouteBuilder MapPipelineEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/pipeline").WithTags("Pipeline").RequireAuthorization(Policies.Admin)
            .WithMetadata(new BodySizeLimit(4 * 1024));
        g.MapGet("/summary", SummaryAsync).Produces<PipelineSummary>().WithName("GetPipelineSummary");
        g.MapGet("/attachments", ListAttachmentsAsync).Produces<List<PipelineAttachmentRow>>().WithName("ListPipelineAttachments");
        g.MapGet("/jobs/failed", ListFailedJobsAsync).Produces<List<FailedJobRow>>().WithName("ListFailedPipelineJobs");
        g.MapPost("/jobs/{id:guid}/retry", RetryJobAsync).Produces<RetryResult>().WithName("RetryPipelineJob");
        g.MapPost("/jobs/retry-failed", RetryAllAsync).Produces<RetryResult>().WithName("RetryFailedPipelineJobs");
        g.MapPost("/attachments/{id:guid}/treat-as-cv", TreatAsCvAsync).Produces<PipelineAttachmentRow>().WithName("TreatAttachmentAsCv");
        g.MapPost("/attachments/{id:guid}/place-again", PlaceAgainAsync).Produces<PipelineAttachmentRow>().WithName("PlaceAttachmentAgain");
        g.MapPost("/attachments/{id:guid}/acknowledge", AcknowledgeAsync).Produces<PipelineAttachmentRow>().WithName("AcknowledgeInfectedAttachment");
        return app;
    }

    // ---- handlers --------------------------------------------------------------------------------

    private static async Task<IResult> SummaryAsync(AppDbContext db, IClock clock, CancellationToken ct)
    {
        var jobs = await db.PipelineJobs.AsNoTracking()
            .Where(j => j.Status != PipelineJobStatus.Done)
            .GroupBy(j => new { j.Kind, j.Status })
            .Select(g => new { g.Key.Kind, g.Key.Status, Count = g.Count() })
            .ToListAsync(ct);
        var stages = PipelineKinds.All.Select(kind => new StageCounters(
            kind,
            jobs.Where(j => j.Kind == kind && j.Status == PipelineJobStatus.Pending).Sum(j => j.Count),
            jobs.Where(j => j.Kind == kind && j.Status == PipelineJobStatus.Running).Sum(j => j.Count),
            jobs.Where(j => j.Kind == kind && j.Status == PipelineJobStatus.Failed).Sum(j => j.Count))).ToList();

        var statuses = await db.Attachments.AsNoTracking().GroupBy(a => a.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        var since = clock.UtcNow.AddHours(-1);
        var failedLastHour = await db.PipelineJobs.AsNoTracking()
            .CountAsync(j => j.Status == PipelineJobStatus.Failed && j.FinishedAt >= since, ct);
        var unacknowledged = await db.Attachments.AsNoTracking()
            .CountAsync(a => a.Status == AttachmentStatus.Infected && a.AlertAcknowledgedAt == null, ct);
        var documents = await db.CvDocuments.AsNoTracking().CountAsync(ct);

        return TypedResults.Ok(new PipelineSummary(
            stages,
            Enum.GetValues<AttachmentStatus>().ToDictionary(s => s.ToString(), s => statuses.Where(x => x.Status == s).Sum(x => x.Count)),
            documents, failedLastHour, unacknowledged));
    }

    private static async Task<IResult> ListAttachmentsAsync(AppDbContext db, string? status, DateTimeOffset? before, bool? unacknowledged, CancellationToken ct)
    {
        var query = db.Attachments.AsNoTracking();
        if (status is not null)
        {
            if (!Enum.TryParse<AttachmentStatus>(status, ignoreCase: false, out var s) || !Enum.IsDefined(s))
                return Invalid("status", "Unknown status.");
            query = query.Where(a => a.Status == s);
        }
        if (unacknowledged == true) query = query.Where(a => a.Status == AttachmentStatus.Infected && a.AlertAcknowledgedAt == null);
        if (before is { } cursor) query = query.Where(a => a.UpdatedAt < cursor);
        var rows = await RowsAsync(db, query.OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id).Take(PageSize), ct);
        return TypedResults.Ok(rows);
    }

    private static async Task<IResult> ListFailedJobsAsync(AppDbContext db, CancellationToken ct)
    {
        var jobs = await db.PipelineJobs.AsNoTracking()
            .Where(j => j.Status == PipelineJobStatus.Failed)
            .OrderByDescending(j => j.FinishedAt).Take(PageSize)
            .Select(j => new FailedJobRow(j.Id, j.Kind, j.EntityId, j.Attempts, j.LastError, j.FinishedAt, j.CreatedAt))
            .ToListAsync(ct);
        return TypedResults.Ok(jobs);
    }

    private static async Task<IResult> RetryJobAsync(Guid id, AppDbContext db, IClock clock, AuditLog audit, CancellationToken ct)
    {
        var job = await db.PipelineJobs.SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return TypedResults.NotFound();
        if (job.Status != PipelineJobStatus.Failed) return Problem(StatusCodes.Status409Conflict, "not_failed", "Only failed jobs can be retried.");
        var requeued = await RequeueAsync(db, [job], clock, ct);
        if (requeued == 0) return Problem(StatusCodes.Status409Conflict, "already_queued", "This step is already queued again.");
        audit.Record(AuditActions.PipelineRetried, "pipeline_job", job.Id.ToString(), new { job.Kind, entityId = job.EntityId });
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(new RetryResult(requeued));
    }

    private static async Task<IResult> RetryAllAsync(AppDbContext db, IClock clock, AuditLog audit, CancellationToken ct)
    {
        var jobs = await db.PipelineJobs.Where(j => j.Status == PipelineJobStatus.Failed)
            .OrderBy(j => j.FinishedAt).Take(MaxBulkRetry).ToListAsync(ct);
        var requeued = await RequeueAsync(db, jobs, clock, ct);
        audit.Record(AuditActions.PipelineRetried, "pipeline_job", null, new { count = requeued, bulk = true });
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(new RetryResult(requeued));
    }

    /// <summary>
    /// The type check said "not a CV" and the email had no CV, so the file was set aside (ADR 0027). An Admin who sees a
    /// CV there overrules it: the document becomes a CV (recorded as theirs), gets the full AI reading, and every file
    /// of it that was set aside is resolved again. AI output stays advisory (rule 5).
    /// </summary>
    private static async Task<IResult> TreatAsCvAsync(Guid id, AppDbContext db, PipelineScheduler scheduler, IClock clock, ICurrentRequest current,
        AuditLog audit, CancellationToken ct)
    {
        var attachment = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        if (attachment is null) return TypedResults.NotFound();
        if (attachment.Status != AttachmentStatus.Ignored || attachment.RejectReason != RejectReasons.NotCv || attachment.DocumentId is not { } documentId)
            return Problem(StatusCodes.Status409Conflict, "not_set_aside", "Only files set aside as not a CV can be treated as a CV.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var document = await db.CvDocuments.SingleAsync(d => d.Id == documentId, ct);
        var previous = document.DocType;
        document.DocType = DocumentType.Cv;
        document.DocTypeBy = "user:" + current.UserId;
        if (document.ExtractionStatus == ExtractionStatus.Skipped) document.ExtractionStatus = ExtractionStatus.Pending;
        var now = clock.UtcNow;
        var setAside = await db.Attachments.Where(a => a.DocumentId == documentId && a.Status == AttachmentStatus.Ignored && a.RejectReason == RejectReasons.NotCv).ToListAsync(ct);
        foreach (var a in setAside) (a.Status, a.RejectReason, a.UpdatedAt) = (AttachmentStatus.Extracted, null, now);
        audit.Record(AuditActions.DocumentTreatedAsCv, "cv_document", document.Id.ToString(), new { attachmentId = id, previous = previous.ToString(), files = setAside.Count });
        await db.SaveChangesAsync(ct);
        if (document.ExtractionStatus == ExtractionStatus.Pending)
            await scheduler.EnqueueAsync(PipelineKinds.DocumentLlmExtract, document.Id, PipelinePriority.Live, ct);
        foreach (var a in setAside) await scheduler.EnqueueAsync(PipelineKinds.AttachmentResolve, a.Id, PipelinePriority.Live, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok((await RowsAsync(db, db.Attachments.AsNoTracking().Where(a => a.Id == id), ct)).Single());
    }

    /// <summary>A letter or certificate held back while its email's CV was disputed: resolved again (after the conflict is settled).</summary>
    private static async Task<IResult> PlaceAgainAsync(Guid id, AppDbContext db, PipelineScheduler scheduler, IClock clock, AuditLog audit, CancellationToken ct)
    {
        var attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == id, ct);
        if (attachment is null) return TypedResults.NotFound();
        if (attachment.Status != AttachmentStatus.Ignored || attachment.RejectReason != RejectReasons.CvDisputed)
            return Problem(StatusCodes.Status409Conflict, "not_held", "Only files held back for a disputed CV can be placed again.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        (attachment.Status, attachment.RejectReason, attachment.UpdatedAt) = (AttachmentStatus.Extracted, null, clock.UtcNow);
        audit.Record(AuditActions.AttachmentPlacedAgain, "attachment", attachment.Id.ToString());
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.AttachmentResolve, attachment.Id, PipelinePriority.Live, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok((await RowsAsync(db, db.Attachments.AsNoTracking().Where(a => a.Id == id), ct)).Single());
    }

    private static async Task<IResult> AcknowledgeAsync(Guid id, AppDbContext db, IClock clock, ICurrentRequest current, AuditLog audit, CancellationToken ct)
    {
        var attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == id, ct);
        if (attachment is null) return TypedResults.NotFound();
        if (attachment.Status != AttachmentStatus.Infected) return Problem(StatusCodes.Status409Conflict, "not_infected", "Only infected-file alerts can be acknowledged.");
        if (attachment.AlertAcknowledgedAt is null)
        {
            attachment.AlertAcknowledgedAt = clock.UtcNow;
            attachment.AlertAcknowledgedBy = current.UserId;
            audit.Record(AuditActions.FileInfectedAcknowledged, "attachment", attachment.Id.ToString());
            await db.SaveChangesAsync(ct);
        }
        var row = (await RowsAsync(db, db.Attachments.AsNoTracking().Where(a => a.Id == id), ct)).Single();
        return TypedResults.Ok(row);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    /// <summary>
    /// Failed → Pending with fresh attempts; a failed attachment goes back to where its failed step starts. A job whose
    /// step was queued again in the meantime (one live job per kind and entity) is left as it is.
    /// </summary>
    private static async Task<int> RequeueAsync(AppDbContext db, List<PipelineJob> jobs, IClock clock, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var requeued = 0;
        foreach (var job in jobs)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var updated = await db.PipelineJobs.Where(j => j.Id == job.Id && j.Status == PipelineJobStatus.Failed).ExecuteUpdateAsync(u => u
                    .SetProperty(j => j.Status, PipelineJobStatus.Pending)
                    .SetProperty(j => j.Attempts, 0)
                    .SetProperty(j => j.RunAfter, now)
                    .SetProperty(j => j.LockedAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.LockedBy, (string?)null)
                    .SetProperty(j => j.FinishedAt, (DateTimeOffset?)null), ct);
                if (updated == 0) continue;
                if (RestartStatus(job.Kind) is { } restart)
                {
                    await db.Attachments.Where(a => a.Id == job.EntityId && a.Status == AttachmentStatus.Failed).ExecuteUpdateAsync(u => u
                        .SetProperty(a => a.Status, restart)
                        .SetProperty(a => a.Error, (string?)null)
                        .SetProperty(a => a.UpdatedAt, now), ct);
                }
                await tx.CommitAsync(ct);
                requeued++;
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                await tx.RollbackAsync(ct); // already queued again
            }
        }
        return requeued;
    }

    private static AttachmentStatus? RestartStatus(string kind) => kind switch
    {
        PipelineKinds.AttachmentFetch => AttachmentStatus.Pending,
        PipelineKinds.AttachmentScan => AttachmentStatus.Downloaded,
        PipelineKinds.AttachmentExtract => AttachmentStatus.Scanned,
        PipelineKinds.AttachmentResolve => AttachmentStatus.Extracted,
        _ => null,
    };

    private static Task<List<PipelineAttachmentRow>> RowsAsync(AppDbContext db, IQueryable<Attachment> attachments, CancellationToken ct) =>
        attachments
            .Join(db.MailMessages.AsNoTracking(), a => a.MessageId, m => m.Id, (a, m) => new { a, m })
            .Select(x => new PipelineAttachmentRow(
                x.a.Id, x.a.MessageId, x.m.SourceId, x.a.FileName, x.a.DeclaredSize, x.a.Status.ToString(), x.a.RejectReason, x.a.Error,
                x.a.DocumentId, x.m.ReceivedAt, x.m.Subject, x.m.FromAddress, x.a.AlertAcknowledgedAt, x.a.CreatedAt, x.a.UpdatedAt))
            .ToListAsync(ct);
}

public sealed record StageCounters(string Kind, int Pending, int Running, int Failed);

public sealed record PipelineSummary(
    List<StageCounters> Stages,
    Dictionary<string, int> Attachments,
    int Documents,
    int FailedLastHour,
    int InfectedUnacknowledged);

public sealed record PipelineAttachmentRow(
    Guid Id, Guid MessageId, Guid SourceId, string? FileName, long DeclaredSize, string Status, string? RejectReason, string? Error,
    Guid? DocumentId, DateTimeOffset ReceivedAt, string? Subject, string? From, DateTimeOffset? AlertAcknowledgedAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record FailedJobRow(Guid Id, string Kind, Guid EntityId, int Attempts, string? LastError, DateTimeOffset? FinishedAt, DateTimeOffset CreatedAt);

public sealed record RetryResult(int Requeued);
