using TalentReservoir.Application.Sorting;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Jobs;

/// <summary>Who is looking: Admins and Recruiters see every job; Hiring managers only the jobs assigned to them (doc 06 §6).</summary>
public sealed record JobViewer(Guid UserId, bool SeesAllJobs);

/// <summary>The editable fields of a job (everything but code, status and rubric).</summary>
public sealed record JobInput(
    string Title,
    string? Department,
    string? Location,
    EmploymentType? EmploymentType,
    Seniority? Seniority,
    string? DescriptionMd,
    string? RequirementsMd,
    DateTimeOffset? OpensAt,
    DateTimeOffset? ClosesAt,
    IReadOnlyList<string>? LegacyAliases);

public enum JobOutcome
{
    Ok,
    NotFound,
    NotEditable,
    StaleRubric,
    InvalidMove,
    InvalidUsers,
    InvalidCompany,
}

public sealed record JobResult(JobOutcome Outcome, Job? Job = null)
{
    public static JobResult Of(JobOutcome outcome) => new(outcome);
}

/// <summary>A job code found in a subject and the job it names (doc 02 §Job code).</summary>
public sealed record ResolvedJobCode(string Found, Guid JobId, string JobCode, string Title, JobStatus Status, JobMatch Match);

/// <summary>Job use cases (doc 10 Phase 2). Every query runs under the tenant filter (ADR 0002).</summary>
public sealed class JobService(
    AppDbContext db, ITenantContext tenant, IClock clock, IIdGenerator ids, AuditLog audit, ICurrentRequest request,
    JobCodeAllocator codes, UserDirectory directory, JobCodeResolver resolver, Pipeline.PipelineScheduler scheduler, Social.JobPostService posts)
{
    public IQueryable<Job> Visible(JobViewer viewer) =>
        viewer.SeesAllJobs ? db.Jobs : db.Jobs.Where(j => db.UserJobAccess.Any(a => a.JobId == j.Id && a.UserId == viewer.UserId));

    /// <param name="company">Only this company's jobs; <see cref="Guid.Empty"/> for group-wide jobs only; null for all.</param>
    public async Task<List<Job>> ListAsync(JobViewer viewer, JobStatus? status, string? query, CancellationToken ct,
        JobSort sort = JobSort.Code, SortDirection direction = SortDirection.Desc, Guid? company = null)
    {
        var jobs = Visible(viewer).AsNoTracking();
        if (status is { } s) jobs = jobs.Where(j => j.Status == s);
        if (company == Guid.Empty) jobs = jobs.Where(j => j.CompanyId == null);
        else if (company is { } c) jobs = jobs.Where(j => j.CompanyId == c);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var pattern = "%" + EscapeLike(query.Trim()) + "%";
            jobs = jobs.Where(j => EF.Functions.ILike(j.Title, pattern, "\\") || EF.Functions.ILike(j.Code, pattern, "\\")
                || (j.Department != null && EF.Functions.ILike(j.Department, pattern, "\\")));
        }
        // Sorted in the database, before the cap, so "oldest first" means the oldest of all of them.
        // ToLower() becomes SQL lower(): the database compares, so the client's culture plays no part (CA1304/CA1311).
#pragma warning disable CA1304, CA1311
        var ordered = sort switch
        {
            JobSort.Title => jobs.By(j => j.Title.ToLower(), direction),
            JobSort.Department => jobs.ByPresent(j => j.Department == null, j => j.Department!.ToLower(), direction),
            // The lifecycle, not the alphabet.
            JobSort.Status => jobs.By(j => j.Status == JobStatus.Draft ? 0 : j.Status == JobStatus.Open ? 1 : j.Status == JobStatus.Closed ? 2
                : j.Status == JobStatus.Archived ? 3 : 4, direction),
            JobSort.Opens => jobs.ByPresent(j => j.OpensAt == null, j => j.OpensAt, direction),
            JobSort.Closes => jobs.ByPresent(j => j.ClosesAt == null, j => j.ClosesAt, direction),
            _ => jobs.By(j => j.CodeYear, direction).ThenBy(j => j.CodeSeq, direction),
        };
#pragma warning restore CA1304, CA1311
        return await ordered.ThenByDescending(j => j.CodeYear).ThenByDescending(j => j.CodeSeq).ThenBy(j => j.Id).Take(500).ToListAsync(ct);
    }

    public Task<Job?> GetAsync(JobViewer viewer, Guid id, CancellationToken ct) =>
        Visible(viewer).AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct);

    /// <param name="companyId">The company the job is for, or null for a group-wide job (ADR 0026). It decides the Job ID's
    /// prefix, so it is set here once and never changes.</param>
    public async Task<JobResult> CreateAsync(JobInput input, bool legacy, Guid? companyId, CancellationToken ct)
    {
        var settings = await OrgSettingsAsync(ct);
        var year = TimeZoneInfo.ConvertTime(clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(settings.DefaultTimeZone)).Year;
        var prefix = settings.JobCodePrefix;
        if (companyId is { } cid)
        {
            // Through the org filter: another organization's company is "not found" (rule 14).
            var company = await db.Companies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == cid, ct);
            if (company is null || company.Archived) return JobResult.Of(JobOutcome.InvalidCompany);
            prefix = company.JobCodePrefix;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var seq = await codes.NextAsync(prefix, year, ct);
        var job = new Job
        {
            Id = ids.NewId(),
            CompanyId = companyId,
            Code = JobCode.Format(prefix, year, seq),
            CodePrefix = prefix,
            CodeYear = year,
            CodeSeq = seq,
            Title = input.Title.Trim(),
            Status = legacy ? JobStatus.Legacy : JobStatus.Draft,
            IsLegacy = legacy,
            CreatedBy = request.UserId,
        };
        Apply(job, input);
        db.Jobs.Add(job);
        audit.Record(AuditActions.JobCreated, "job", job.Id.ToString(), new { code = job.Code, legacy, companyId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new JobResult(JobOutcome.Ok, job);
    }

    public async Task<JobResult> UpdateAsync(Guid id, JobInput input, CancellationToken ct)
    {
        var job = await db.Jobs.SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return JobResult.Of(JobOutcome.NotFound);
        if (!JobLifecycle.IsEditable(job)) return JobResult.Of(JobOutcome.NotEditable);
        Apply(job, input);
        var changed = db.Entry(job).Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToList();
        if (changed.Count == 0) return new JobResult(JobOutcome.Ok, job);
        audit.Record(AuditActions.JobUpdated, "job", job.Id.ToString(), new { fields = changed });
        if (changed.Contains(nameof(Job.Title)))
        {
            // Applicants' search documents show the job's title: refresh them with the change (doc 05 §4).
            var now = clock.UtcNow;
            var applicants = await db.Applications.AsNoTracking().Where(a => a.JobId == job.Id).Select(a => a.CandidateId).Distinct().ToListAsync(ct);
            db.SearchOutbox.AddRange(applicants.Select(c => new Domain.Pipeline.SearchOutboxEntry { EntityId = c, Op = Domain.Pipeline.SearchOp.Upsert, CreatedAt = now }));
        }
        await db.SaveChangesAsync(ct);
        return new JobResult(JobOutcome.Ok, job);
    }

    /// <summary>Saves a new rubric version. <paramref name="baseVersion"/> must be the version the editor started from.</summary>
    public async Task<JobResult> SaveRubricAsync(Guid id, int baseVersion, Rubric rubric, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return JobResult.Of(JobOutcome.NotFound);
        if (!JobLifecycle.IsEditable(job)) return JobResult.Of(JobOutcome.NotEditable);
        if (job.RubricVersion != baseVersion) return new JobResult(JobOutcome.StaleRubric, job);

        var next = rubric.Normalized();
        next.Version = job.RubricVersion + 1;
        if (Rubric.FromJson(job.RubricJson) is var current && SameContent(current, next)) return new JobResult(JobOutcome.Ok, job);

        // Optimistic concurrency only for the rubric: the UPDATE applies only if nobody saved a version in
        // between. Other job edits don't compete with it (review L2).
        var json = next.ToJson();
        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var updated = await db.Jobs.Where(j => j.Id == id && j.RubricVersion == baseVersion && j.Status != JobStatus.Archived)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.RubricJson, json).SetProperty(j => j.RubricVersion, next.Version).SetProperty(j => j.UpdatedAt, now), ct);
        if (updated == 0) return JobResult.Of(JobOutcome.StaleRubric);
        audit.Record(AuditActions.JobRubricChanged, "job", job.Id.ToString(),
            new { from = baseVersion, to = next.Version, criteria = next.Criteria.Count, knockout = next.Knockout.Count });
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.JobRescore, job.Id, PipelinePriority.Backlog, ct); // doc 04 §6 re-scoring
        await tx.CommitAsync(ct);
        job.RubricJson = json;
        job.RubricVersion = next.Version;
        job.UpdatedAt = now;
        return new JobResult(JobOutcome.Ok, job);
    }

    public async Task<JobResult> ChangeStatusAsync(Guid id, JobStatus to, CancellationToken ct)
    {
        var job = await db.Jobs.SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return JobResult.Of(JobOutcome.NotFound);
        if (job.Status == to) return new JobResult(JobOutcome.Ok, job);
        var from = job.Status;
        if (!JobLifecycle.Move(job, to, clock.UtcNow)) return new JobResult(JobOutcome.InvalidMove, job);
        audit.Record(AuditActions.JobStatusChanged, "job", job.Id.ToString(), new { from = from.ToString(), to = to.ToString() });
        await db.SaveChangesAsync(ct);
        if (from == JobStatus.Open)
        {
            await posts.UnscheduleOpeningsAsync(job.Id, ct); // no announcement for a job that no longer takes applications
            await db.SaveChangesAsync(ct);
        }
        if (to == JobStatus.Closed) await posts.AnnounceFilledAsync(job, ct); // only when the org turned it on (doc 07 §2)
        return new JobResult(JobOutcome.Ok, job);
    }

    public Task<List<Guid>> HiringManagersAsync(Guid jobId, CancellationToken ct) =>
        db.UserJobAccess.AsNoTracking().Where(a => a.JobId == jobId).Select(a => a.UserId).ToListAsync(ct);

    /// <summary>Replaces the hiring managers who can see a job. Only active Hiring managers of this org qualify.</summary>
    public async Task<JobResult> SetHiringManagersAsync(Guid jobId, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        if (!await db.Jobs.AnyAsync(j => j.Id == jobId, ct)) return JobResult.Of(JobOutcome.NotFound);
        var wanted = userIds.ToHashSet();
        var current = await db.UserJobAccess.Where(a => a.JobId == jobId).ToListAsync(ct);
        var removed = current.Where(a => !wanted.Contains(a.UserId)).ToList();
        var added = wanted.Except(current.Select(a => a.UserId)).ToList();
        // Only new grants are checked, so removing someone who is no longer eligible always works (review M1).
        if (added.Count > 0)
        {
            var roles = await directory.RolesByUserAsync(ct);
            var eligible = await directory.Users.Where(u => added.Contains(u.Id) && u.IsActive).Select(u => u.Id).ToListAsync(ct);
            if (eligible.Count != added.Count || eligible.Any(u => roles.GetValueOrDefault(u) != Roles.HiringManager))
                return JobResult.Of(JobOutcome.InvalidUsers);
        }
        if (removed.Count == 0 && added.Count == 0) return JobResult.Of(JobOutcome.Ok);
        db.UserJobAccess.RemoveRange(removed);
        foreach (var userId in added)
            db.UserJobAccess.Add(new UserJobAccess { UserId = userId, JobId = jobId, GrantedBy = request.UserId, GrantedAt = clock.UtcNow });
        audit.Record(AuditActions.JobAccessChanged, "job", jobId.ToString(), new { added, removed = removed.Select(a => a.UserId) });
        await db.SaveChangesAsync(ct);
        return JobResult.Of(JobOutcome.Ok);
    }

    /// <summary>
    /// Finds job codes in a subject and the jobs they name (doc 02 §Job code). A valid check character on an
    /// existing job is <see cref="JobMatch.Exact"/>; a missing or wrong one is <see cref="JobMatch.Probable"/>,
    /// and only for an open job. Codes written with an older prefix of this org still match.
    /// </summary>
    public Task<IReadOnlyList<ResolvedJobCode>> ResolveAsync(string? subject, CancellationToken ct) => resolver.ResolveAsync(subject, ct);

    private static void Apply(Job job, JobInput input)
    {
        job.Title = input.Title.Trim();
        job.Department = Clean(input.Department);
        job.Location = Clean(input.Location);
        job.EmploymentType = input.EmploymentType;
        job.Seniority = input.Seniority;
        job.DescriptionMd = string.IsNullOrWhiteSpace(input.DescriptionMd) ? null : input.DescriptionMd;
        job.RequirementsMd = string.IsNullOrWhiteSpace(input.RequirementsMd) ? null : input.RequirementsMd;
        job.OpensAt = input.OpensAt;
        job.ClosesAt = input.ClosesAt;
        var aliases = (input.LegacyAliases ?? []).Select(a => a.Trim()).Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!aliases.SequenceEqual(job.LegacyAliases, StringComparer.Ordinal)) job.LegacyAliases = aliases;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool SameContent(Rubric a, Rubric b) =>
        new Rubric { Criteria = a.Criteria, Knockout = a.Knockout }.ToJson() == new Rubric { Criteria = b.Criteria, Knockout = b.Knockout }.ToJson();

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private async Task<OrgSettings> OrgSettingsAsync(CancellationToken ct)
    {
        var json = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        return OrgSettings.FromJson(json);
    }
}

/// <summary>What the jobs list can be sorted by (Code: the year and number in the Job ID, i.e. creation order).</summary>
public enum JobSort { Code, Title, Department, Status, Opens, Closes }
