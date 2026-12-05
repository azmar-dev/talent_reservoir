using TalentReservoir.Domain.Common;
using TalentReservoir.Domain.Jobs;

namespace TalentReservoir.Domain.Candidates;

public enum Attribution { Exact, Probable, Inferred, Manual, Unassigned }

public enum ApplicationStage { New, Shortlisted, Interview, Offer, Hired, Rejected, Withdrawn }

/// <summary>
/// A submission: one candidate, one CV document, one job or none (doc 02 §Applications). The same CV to the same job
/// again is the same application with one more message (unique with NULLS NOT DISTINCT). Called JobApplication in code
/// to avoid clashing with the Application layer's namespace; the table is <c>applications</c>.
/// </summary>
public sealed class JobApplication : IOrgScoped
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid CandidateId { get; set; }
    public Guid? JobId { get; set; }
    public Guid DocumentId { get; set; }

    /// <summary>The first message that delivered it; every message is in application_messages.</summary>
    public Guid MessageId { get; set; }
    public Guid SourceId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public Attribution Attribution { get; set; } = Attribution.Unassigned;
    public float? AttributionConfidence { get; set; }

    /// <summary>Backlog AI attribution below the auto-apply threshold: the job it suggests (with <see cref="AttributionConfidence"/>).</summary>
    public Guid? SuggestedJobId { get; set; }

    /// <summary>Rule 5: which model and prompt attributed or suggested the job, and its one-line reason.</summary>
    public string? AttributionModel { get; set; }
    public string? AttributionPromptVersion { get; set; }
    public string? AttributionReason { get; set; }

    public const int MaxAttributionReasonLength = 200;
    public ApplicationStage Stage { get; set; } = ApplicationStage.New;
    /// <summary>A HiringManager's suggested stage (doc 06 §6): a Recruiter or Admin accepts it by changing the stage.</summary>
    public ApplicationStage? SuggestedStage { get; set; }
    public Guid? SuggestedBy { get; set; }
    public DateTimeOffset? SuggestedAt { get; set; }

    /// <summary>Advisory job fit (doc 04 §6, rule 5); <see cref="FitBreakdownJson"/> holds everything it came from.</summary>
    public short? FitScore { get; set; }
    public short? FitRating { get; set; }
    public bool KnockoutFailed { get; set; }
    public string? FitBreakdownJson { get; set; }
    public int? ScoredWithRubricVersion { get; set; }
    public string? ScoredModel { get; set; }
    public string? ScoredPromptVersion { get; set; }
    public DateTimeOffset? ScoredAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public static Attribution FromMatch(JobMatch match) => match switch
    {
        JobMatch.Exact => Attribution.Exact,
        JobMatch.Probable => Attribution.Probable,
        JobMatch.Inferred => Attribution.Inferred,
        JobMatch.Manual => Attribution.Manual,
        _ => Attribution.Unassigned,
    };
}

/// <summary>Every email that delivered an application ("times received" counts these).</summary>
public sealed class ApplicationMessage : IOrgScoped
{
    public Guid OrgId { get; set; }
    public Guid ApplicationId { get; set; }
    public Guid MessageId { get; set; }

    /// <summary>Whether the sender's address was one of the candidate's emails when it was received. False means a
    /// third party delivered it (a recruiter, a colleague, or someone resending another person's CV): shown for review.</summary>
    public bool FromCandidate { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
