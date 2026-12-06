using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Jobs;

public enum JobTextDraftStatus { Pending, Ready, Failed }

/// <summary>
/// A "Write with AI" request from the job form: the AI drafts a description and requirements from the job's title,
/// department, location, employment type and seniority, in the language the person chose. The API has no egress
/// (ADR 0003), so the Worker answers and the form polls. Only the person who asked reads it. The draft is advice:
/// the person edits it in the form, and nothing is saved to a job until they save the form (rule 5).
/// </summary>
public sealed class JobTextDraft : IOrgScoped, IAuditedEntity
{
    public const int MaxDescriptionLength = 6000;
    public const int MaxRequirementsLength = 4000;
    public const int MaxErrorLength = 300;

    /// <summary>How many drafts one person may ask for in an hour (each is a paid AI call).</summary>
    public const int HourlyLimit = 20;

    /// <summary>
    /// How long the form waits. A draft still pending after this is failed rather than written: nobody would read it,
    /// and the AI call would be paid for nothing (review M1).
    /// </summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RequestedBy { get; set; }

    /// <summary>"en", "ar" or "ckb".</summary>
    public string Language { get; set; } = "en";

    public string Title { get; set; } = "";
    public string? Department { get; set; }
    public string? Location { get; set; }
    public EmploymentType? EmploymentType { get; set; }
    public Seniority? Seniority { get; set; }

    public JobTextDraftStatus Status { get; set; } = JobTextDraftStatus.Pending;
    public string? DescriptionMd { get; set; }
    public string? RequirementsMd { get; set; }

    /// <summary>Lines of the AI's answer left out because they named a protected attribute (rule 4).</summary>
    public int RemovedLines { get; set; }

    /// <summary>Who wrote it (rule 5).</summary>
    public string? Model { get; set; }
    public string? PromptVersion { get; set; }

    /// <summary>Why it failed, safe to show: no job text, no secrets.</summary>
    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
