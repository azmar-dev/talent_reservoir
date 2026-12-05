using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Backlog;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Backlog;

public sealed record BacklogSourceRow(Guid Id, string Name, string Mode, DateTimeOffset? BackfillBefore, bool Enabled, int Messages, DateTimeOffset? Oldest);

/// <param name="Basis">"history" when token counts come from this org's past extractions, "default" otherwise.</param>
public sealed record BacklogCostEstimate(int Calls, decimal? CostUsd, bool Batch, string? Provider, string? Model, string Basis);

public sealed record BacklogOverview(
    string Status, DateTimeOffset? StartedAt, List<BacklogSourceRow> Sources,
    int Messages, int WithCvs, int Processed, int Waiting, int CvsWaiting, int AwaitingAi,
    int Applications, int Attributed, int Unassigned, int Suggested, int NoRoleInSubject,
    BacklogCostEstimate Extraction, BacklogCostEstimate Attribution, TimeSpan? Duration, double? PerHour, TimeSpan? Eta, decimal SpentUsd);

public sealed record ClusterMember(string Key, int Emails);

public sealed record ClusterRow(string Id, string Label, int Emails, DateTimeOffset First, DateTimeOffset Last, List<ClusterMember> Members, Guid? SuggestedJobId);

/// <param name="Remaining">Emails of these keys left for another click (large clusters are mapped in parts).</param>
public sealed record MapResult(int Messages, int Applications, int Aliases, int Remaining = 0);

public enum BacklogError { None, NotFound, Conflict }

/// <summary>
/// Admin → Backlog (doc 03 §7, ADR 0015): the estimate before starting, start and pause, progress, subject clusters
/// and mapping a cluster to a job, and queuing AI attribution for what clusters do not cover.
/// </summary>
public sealed class BacklogService(
    AppDbContext db, ITenantContext tenant, IClock clock, IIdGenerator ids, AuditLog audit, CandidateWorkspace workspace, PipelineScheduler scheduler)
{
    public const int MaxClusters = 200;

    /// <summary>The most frequent distinct subject keys clustered per request; rarer spellings are left to AI attribution.</summary>
    public const int MaxGroups = 5_000;

    /// <summary>Applications assigned per mapping request; the rest stay in the cluster for the next click (review M5).</summary>
    public const int MaxMapApplications = 2_000;
    public const int MaxMembers = 40;
    public const int MaxMapKeys = 500;
    public const int MaxAttributionQueue = 10_000;
    public const int KeyFillBatch = 1_000;

    /// <summary>Attachment states a message's CVs are still moving through.</summary>
    private static readonly AttachmentStatus[] InFlight = [AttachmentStatus.Pending, AttachmentStatus.Downloaded, AttachmentStatus.Scanned, AttachmentStatus.Extracted];

    /// <summary>First copies of historical mail that carried files (the work of the import).</summary>
    private IQueryable<MailMessage> BacklogWithFiles => db.MailMessages.Where(m => m.IsBacklog && m.DuplicateOfId == null && (m.AttachmentCount > 0 || !m.AttachmentsListed));

    private IQueryable<MailMessage> Waiting => BacklogWithFiles.Where(m =>
        db.PipelineJobs.Any(j => j.Kind == PipelineKinds.MessageAttachments && j.EntityId == m.Id && (j.Status == PipelineJobStatus.Pending || j.Status == PipelineJobStatus.Running))
        || db.Attachments.Any(a => a.MessageId == m.Id && InFlight.Contains(a.Status)));

    private IQueryable<JobApplication> BacklogApplications =>
        db.Applications.Where(a => db.MailMessages.Any(m => m.Id == a.MessageId && m.IsBacklog));

    public async Task<BacklogOverview> OverviewAsync(CancellationToken ct)
    {
        var import = await db.BacklogImports.AsNoTracking().SingleOrDefaultAsync(ct);
        var sources = await db.MailSources.AsNoTracking().OrderBy(s => s.Name)
            .Select(s => new BacklogSourceRow(s.Id, s.Name, s.Mode.ToString(), s.BackfillBefore, s.Enabled,
                db.MailMessages.Count(m => m.SourceId == s.Id && m.IsBacklog),
                db.MailMessages.Where(m => m.SourceId == s.Id && m.IsBacklog).Min(m => (DateTimeOffset?)m.ReceivedAt)))
            .ToListAsync(ct);
        var messages = await db.MailMessages.CountAsync(m => m.IsBacklog && m.DuplicateOfId == null, ct);
        var withCvs = await BacklogWithFiles.CountAsync(ct);
        var waiting = await Waiting.CountAsync(ct);
        var cvsWaiting = await Waiting.SumAsync(m => (int?)Math.Max(m.AttachmentCount, 1), ct) ?? 0;
        var awaitingAi = await db.CvDocuments.CountAsync(d => d.ExtractionStatus == ExtractionStatus.Pending
            && db.Attachments.Any(a => a.DocumentId == d.Id && db.MailMessages.Any(m => m.Id == a.MessageId && m.IsBacklog)), ct);
        var applications = await BacklogApplications.CountAsync(ct);
        var unassigned = await BacklogApplications.CountAsync(a => a.JobId == null, ct);
        var suggested = await BacklogApplications.CountAsync(a => a.JobId == null && a.SuggestedJobId != null, ct);
        var noRole = await BacklogWithFiles.CountAsync(m => m.JobId == null && m.SubjectKey == "", ct);
        var toAttribute = await BacklogApplications.CountAsync(a => a.JobId == null && a.AttributionPromptVersion == null, ct);

        var extraction = await EstimateAsync(LlmPurpose.Extraction, cvsWaiting, ct);
        var attribution = await EstimateAsync(LlmPurpose.Attribution, toAttribute, ct);
        var rpm = await db.LlmRoutes.AsNoTracking().Where(r => r.Purpose == LlmPurpose.Extraction)
            .Join(db.LlmProviders, r => r.ProviderId, p => p.Id, (r, p) => (int?)p.Rpm).SingleOrDefaultAsync(ct);
        var processed = withCvs - waiting;
        var now = clock.UtcNow;
        var spent = import?.StartedAt is { } started
            ? await db.LlmUsage.AsNoTracking().Where(u => u.Backlog && u.At >= started).SumAsync(u => u.CostUsd, ct) : 0m;

        // Before starting: the estimate. While running: the measured rate, once there is enough of it to mean something.
        double? perHour = null;
        TimeSpan? eta = null;
        if (import is { Status: BacklogImportStatus.Running, ResumedAt: { } since } && now - since >= TimeSpan.FromMinutes(2) && processed > import.ProcessedAtResume)
        {
            perHour = (processed - import.ProcessedAtResume) / (now - since).TotalHours;
            eta = TimeSpan.FromHours(waiting / perHour.Value);
        }
        var duration = waiting == 0 ? (TimeSpan?)null : BacklogEstimate.Duration(cvsWaiting, BacklogEstimate.DefaultSecondsPerCv, extraction.Batch ? null : rpm);
        return new BacklogOverview((import?.Status ?? BacklogImportStatus.NotStarted).ToString(), import?.StartedAt, sources,
            messages, withCvs, processed, waiting, cvsWaiting, awaitingAi, applications, applications - unassigned, unassigned, suggested, noRole,
            extraction, attribution, duration, perHour, eta, decimal.Round(spent, 2));
    }

    /// <summary>Cost of <paramref name="calls"/> calls on the provider routed for a purpose, from this org's history when it has enough.</summary>
    private async Task<BacklogCostEstimate> EstimateAsync(string purpose, int calls, CancellationToken ct)
    {
        var provider = await db.LlmRoutes.AsNoTracking().Where(r => r.Purpose == purpose)
            .Join(db.LlmProviders.Where(p => p.Enabled), r => r.ProviderId, p => p.Id, (r, p) => p).SingleOrDefaultAsync(ct);
        var (input, output) = purpose == LlmPurpose.Attribution
            ? (BacklogEstimate.AttributionInputTokens, BacklogEstimate.AttributionOutputTokens)
            : (BacklogEstimate.DefaultExtractionInputTokens, BacklogEstimate.DefaultExtractionOutputTokens);
        var basis = "default";
        var since = clock.UtcNow.AddDays(-90);
        var history = await db.LlmUsage.AsNoTracking().Where(u => u.Purpose == purpose && u.Valid && !u.Repair && u.At >= since)
            .GroupBy(_ => 1).Select(g => new { Count = g.Count(), In = g.Average(u => u.InputTokens), Out = g.Average(u => u.OutputTokens) })
            .SingleOrDefaultAsync(ct);
        if (history is { Count: >= 20 })
        {
            (input, output, basis) = ((int)Math.Ceiling(history.In), (int)Math.Ceiling(history.Out), "history");
        }
        if (provider is null) return new BacklogCostEstimate(calls, null, false, null, null, basis);
        var batch = provider.UseBatchForBacklog && provider.Kind == LlmProviderKind.Gemini;
        return new BacklogCostEstimate(calls, BacklogEstimate.Cost(calls, input, output, provider.CostInPer1M, provider.CostOutPer1M, batch),
            batch, provider.Key, provider.Model, basis);
    }

    public async Task StartAsync(Guid userId, CancellationToken ct)
    {
        var import = await db.BacklogImports.SingleOrDefaultAsync(ct);
        var now = clock.UtcNow;
        if (import is null)
        {
            import = new BacklogImport { Id = ids.NewId(), StartedAt = now, StartedBy = userId };
            db.BacklogImports.Add(import);
        }
        if (import.Status == BacklogImportStatus.Running) return;
        import.StartedAt ??= now;
        import.StartedBy ??= userId;
        (import.Status, import.ResumedAt, import.UpdatedAt) = (BacklogImportStatus.Running, now, now);
        import.ProcessedAtResume = await BacklogWithFiles.CountAsync(ct) - await Waiting.CountAsync(ct);
        audit.Record(AuditActions.BacklogStarted, "backlog", tenant.OrgId.ToString());
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Stops new backlog work; what is running finishes. Live mail is unaffected.</summary>
    public async Task<BacklogError> PauseAsync(CancellationToken ct)
    {
        var import = await db.BacklogImports.SingleOrDefaultAsync(ct);
        if (import is not { Status: BacklogImportStatus.Running }) return BacklogError.Conflict;
        (import.Status, import.UpdatedAt) = (BacklogImportStatus.Paused, clock.UtcNow);
        audit.Record(AuditActions.BacklogPaused, "backlog", tenant.OrgId.ToString());
        await db.SaveChangesAsync(ct);
        return BacklogError.None;
    }

    /// <summary>
    /// Subject clusters of the historical mail that has no job yet, largest first (doc 03 §7). Keys of mail stored
    /// before Phase 9 are computed here once.
    /// </summary>
    public async Task<List<ClusterRow>> ClustersAsync(CancellationToken ct)
    {
        await FillKeysAsync(ct);
        var groups = await Unattributed()
            .GroupBy(m => m.SubjectKey!)
            .Select(g => new { g.Key, Emails = g.Count(), First = g.Min(m => m.ReceivedAt), Last = g.Max(m => m.ReceivedAt) })
            .OrderByDescending(g => g.Emails).ThenBy(g => g.Key).Take(MaxGroups) // bounded work whatever senders write (review M4)
            .Select(g => new SubjectGroup(g.Key, g.Emails, g.First, g.Last))
            .ToListAsync(ct);
        var clusters = SubjectClusters.Build(groups).Take(MaxClusters).ToList();

        // A job whose title or legacy aliases read like the cluster is offered first in the picker.
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.Status != JobStatus.Archived && j.Status != JobStatus.Draft)
            .Select(j => new { j.Id, j.Title, j.LegacyAliases }).ToListAsync(ct);
        var jobKeys = jobs.Select(j => (j.Id, Keys: j.LegacyAliases.Select(a => SubjectKey.From(a)).Append(SubjectKey.From(j.Title)).Where(k => k.Length > 0).ToList())).ToList();
        return [.. clusters.Select(c =>
        {
            var best = jobKeys.Select(j => (j.Id, Score: j.Keys.Count == 0 ? 0 : j.Keys.Max(k => SubjectKey.Similarity(k, c.Label))))
                .Where(x => x.Score >= SubjectClusters.Threshold).OrderByDescending(x => x.Score).FirstOrDefault();
            return new ClusterRow(c.Id, c.Label, c.Emails, c.First, c.Last,
                [.. c.Members.Take(MaxMembers).Select(m => new ClusterMember(m.Key, m.Emails))], best.Id == Guid.Empty ? null : best.Id);
        })];
    }

    /// <summary>Historical mail with files and no job: neither on the message nor on any application it delivered.</summary>
    private IQueryable<MailMessage> Unattributed() => BacklogWithFiles.Where(m => m.JobId == null && m.SubjectKey != null && m.SubjectKey != ""
        && !db.Applications.Any(a => a.MessageId == m.Id && a.JobId != null));

    private async Task FillKeysAsync(CancellationToken ct)
    {
        while (true)
        {
            var batch = await db.MailMessages.Where(m => m.IsBacklog && m.SubjectKey == null).OrderBy(m => m.Id).Take(KeyFillBatch).ToListAsync(ct);
            if (batch.Count == 0) return;
            foreach (var m in batch) m.SubjectKey = SubjectKey.From(m.Subject, m.FromName);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Maps subject keys (a cluster, or the members an admin kept) to a job: unprocessed mail gets the job before its
    /// CVs are resolved, unassigned applications are assigned (Manual), and the keys become the job's legacy aliases
    /// so mail with the same subject found later is attributed on arrival (doc 03 §7).
    /// </summary>
    public async Task<(BacklogError, MapResult?)> MapAsync(IReadOnlyCollection<string> keys, Guid jobId, CancellationToken ct)
    {
        var job = await db.Jobs.SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return (BacklogError.NotFound, null);
        if (job.Status is JobStatus.Archived or JobStatus.Draft) return (BacklogError.Conflict, null);
        var asked = keys.Select(k => SubjectKey.From(k)).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxMapKeys).ToList();
        // Only keys that real historical mail has become aliases (review L6).
        var wanted = await db.MailMessages.Where(m => m.IsBacklog && asked.Contains(m.SubjectKey!)).Select(m => m.SubjectKey!).Distinct().ToListAsync(ct);
        if (wanted.Count == 0) return (BacklogError.Conflict, null);

        // Messages whose applications fit in this request; the remainder stays unattributed for the next click.
        var candidates = await Unattributed().Where(m => wanted.Contains(m.SubjectKey!)).OrderBy(m => m.ReceivedAt)
            .Select(m => new { m.Id, Apps = db.Applications.Count(a => a.MessageId == m.Id && a.JobId == null) }).ToListAsync(ct);
        var messageIds = new List<Guid>();
        var budget = 0;
        foreach (var c in candidates)
        {
            if (budget + c.Apps > MaxMapApplications && messageIds.Count > 0) break;
            messageIds.Add(c.Id);
            budget += c.Apps;
        }
        var remaining = candidates.Count - messageIds.Count;
        var marked = await db.MailMessages.Where(m => messageIds.Contains(m.Id) && m.JobId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.JobId, jobId).SetProperty(m => m.JobMatch, JobMatch.Manual), ct);
        var applications = await db.Applications.Where(a => a.JobId == null && messageIds.Contains(a.MessageId)).Select(a => a.Id).ToListAsync(ct);
        var assigned = 0;
        foreach (var id in applications)
            if ((await workspace.AssignAsync(id, jobId, ct)).Item1 == WorkspaceError.None) assigned++;

        job = await db.Jobs.SingleAsync(j => j.Id == jobId, ct); // a failed assignment clears the change tracker
        var aliases = job.LegacyAliases.ToList();
        var known = aliases.Select(a => SubjectKey.From(a)).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        foreach (var key in wanted)
        {
            if (aliases.Count >= Job.MaxAliases) break;
            if (!known.Add(key)) continue;
            aliases.Add(key.Length <= Job.MaxAliasLength ? key : key[..Job.MaxAliasLength]);
            added++;
        }
        if (added > 0)
        {
            job.LegacyAliases = aliases;
            job.UpdatedAt = clock.UtcNow;
        }
        audit.Record(AuditActions.BacklogMapped, "job", jobId.ToString(), new { keys = wanted.Count, messages = marked, applications = assigned, aliases = added });
        await db.SaveChangesAsync(ct);
        return (BacklogError.None, new MapResult(marked, assigned, added, remaining));
    }

    /// <summary>Queues AI attribution for unassigned historical applications not tried yet; runs while the import runs.</summary>
    public async Task<int> RequestAttributionAsync(CancellationToken ct)
    {
        var queued = await BacklogApplications.Where(a => a.JobId == null && a.AttributionPromptVersion == null)
            .OrderBy(a => a.ReceivedAt).Select(a => a.Id).Take(MaxAttributionQueue).ToListAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var id in queued) await scheduler.EnqueueAsync(PipelineKinds.ApplicationAttribute, id, PipelinePriority.Backlog, ct);
        audit.Record(AuditActions.BacklogAttributionRequested, "backlog", tenant.OrgId.ToString(), new { applications = queued.Count });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return queued.Count;
    }
}

/// <summary>
/// Legacy aliases as subject keys (doc 03 §7): historical mail whose subject reduces to an alias of exactly one job
/// is attributed to it on arrival (JobMatch Probable, ADR 0015). Archived jobs take no new applications.
/// </summary>
public sealed class LegacyAliasMatcher(AppDbContext db)
{
    public async Task<IReadOnlyDictionary<string, Guid>> LoadAsync(CancellationToken ct)
    {
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.Status != JobStatus.Archived && j.LegacyAliases.Count > 0)
            .Select(j => new { j.Id, j.LegacyAliases }).ToListAsync(ct);
        var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in jobs)
            foreach (var key in job.LegacyAliases.Select(a => SubjectKey.From(a)).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal))
                if (!map.TryAdd(key, job.Id) && map[key] != job.Id) ambiguous.Add(key);
        foreach (var key in ambiguous) map.Remove(key);
        return map;
    }
}
