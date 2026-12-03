using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Jobs;

/// <summary>Last issued job sequence number per organization and year (codes are never reused).</summary>
public sealed class JobCodeSequence : IOrgScoped
{
    public Guid OrgId { get; set; }
    public int Year { get; set; }
    public int LastSeq { get; set; }
}

/// <summary>A hiring manager's access to one job (doc 02 user_job_access, doc 06 §6): they see only these jobs.</summary>
public sealed class UserJobAccess : IOrgScoped
{
    public Guid OrgId { get; set; }
    public Guid UserId { get; set; }
    public Guid JobId { get; set; }
    public Guid? GrantedBy { get; set; }
    public DateTimeOffset GrantedAt { get; set; }
}

/// <summary>How an email was tied to a job (doc 02 applications.job_match).</summary>
public enum JobMatch
{
    /// <summary>The code's check character is valid and the job exists.</summary>
    Exact,

    /// <summary>Year and sequence match an open job, but the check character is missing or wrong.</summary>
    Probable,

    /// <summary>Attributed by the backlog LLM inference (doc 03).</summary>
    Inferred,

    /// <summary>Set by a person.</summary>
    Manual,

    None,
}
