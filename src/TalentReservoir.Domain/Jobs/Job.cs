using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Jobs;

/// <summary>
/// A job opening (doc 02 §Jobs). Its code is issued once at creation and never changes or gets reused, even
/// for drafts and legacy jobs, so it can be printed before the job opens (ADR 0008).
/// </summary>
public sealed class Job : IOrgScoped, IAuditedEntity
{
    public const int MaxAliases = 50;
    public const int MaxAliasLength = 200;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }

    /// <summary>The full code, e.g. <c>JOB-2026-0042-K</c>. Prefix, year and sequence are stored too for matching.</summary>
    public required string Code { get; set; }
    public required string CodePrefix { get; set; }
    public int CodeYear { get; set; }
    public int CodeSeq { get; set; }

    /// <summary>The company the job is for (ADR 0026); null for a group-wide job.</summary>
    public Guid? CompanyId { get; set; }

    public required string Title { get; set; }
    public string? Department { get; set; }
    public string? Location { get; set; }
    public EmploymentType? EmploymentType { get; set; }
    public Seniority? Seniority { get; set; }
    public string? DescriptionMd { get; set; }
    public string? RequirementsMd { get; set; }

    public JobStatus Status { get; set; } = JobStatus.Draft;
    public DateTimeOffset? OpensAt { get; set; }
    public DateTimeOffset? ClosesAt { get; set; }

    /// <summary>Created to attribute backlog CVs (doc 03 §backlog); never opens.</summary>
    public bool IsLegacy { get; set; }

    /// <summary>Subject phrases mapped to this job, so backlog and future emails without a code still match.</summary>
    public List<string> LegacyAliases { get; set; } = [];

    /// <summary>The rubric as JSON (doc 04 §6, <see cref="Rubric"/>); its version is mirrored in <see cref="RubricVersion"/>.</summary>
    public string RubricJson { get; set; } = Rubric.Empty.ToJson();
    public int RubricVersion { get; set; } = 1;

    public Guid? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

public enum JobStatus
{
    Draft,
    Open,
    Closed,
    Archived,
    Legacy,
}

public enum EmploymentType
{
    FullTime,
    PartTime,
    Contract,
    Temporary,
    Internship,
}

/// <summary>Same levels as the CV extraction schema (cv_extraction.v1.json), so matching can compare them.</summary>
public enum Seniority
{
    Intern,
    Junior,
    Mid,
    Senior,
    Lead,
    Manager,
    Director,
    Executive,
}

/// <summary>
/// Allowed status changes (ADR 0008). Regular jobs: Draft → Open ⇄ Closed → Archived (and back to Closed);
/// a draft can be archived. Legacy jobs only move between Legacy and Archived. A job never becomes a draft again.
/// </summary>
public static class JobLifecycle
{
    private static readonly HashSet<(JobStatus From, JobStatus To)> Allowed =
    [
        (JobStatus.Draft, JobStatus.Open),
        (JobStatus.Draft, JobStatus.Archived),
        (JobStatus.Open, JobStatus.Closed),
        (JobStatus.Closed, JobStatus.Open),
        (JobStatus.Closed, JobStatus.Archived),
        (JobStatus.Legacy, JobStatus.Archived),
    ];

    public static bool CanMove(Job job, JobStatus to)
    {
        if (job.Status == JobStatus.Archived)
            return to == (job.IsLegacy ? JobStatus.Legacy : JobStatus.Closed);
        return Allowed.Contains((job.Status, to));
    }

    public static IReadOnlyList<JobStatus> NextStatuses(Job job) =>
        Enum.GetValues<JobStatus>().Where(s => CanMove(job, s)).ToList();

    /// <summary>Archived jobs are read-only until restored.</summary>
    public static bool IsEditable(Job job) => job.Status != JobStatus.Archived;

    /// <summary>Applies a permitted move and keeps the dates consistent. Returns false (and changes nothing) otherwise.</summary>
    public static bool Move(Job job, JobStatus to, DateTimeOffset now)
    {
        if (!CanMove(job, to)) return false;
        switch (to)
        {
            case JobStatus.Open:
                job.OpensAt ??= now;
                if (job.ClosesAt is { } closes && closes <= now) job.ClosesAt = null; // reopened: the old end date no longer applies
                break;
            case JobStatus.Closed when job.Status == JobStatus.Open:
                // Never before the opening date (a job opened early with a future start date, review L1).
                var at = job.OpensAt is { } opens && opens > now ? opens : now;
                if (job.ClosesAt is null || job.ClosesAt > at) job.ClosesAt = at;
                break;
        }
        job.Status = to;
        return true;
    }
}
