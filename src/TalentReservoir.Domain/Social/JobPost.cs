using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Social;

public enum JobPostStatus { Draft, Scheduled, Publishing, Published, Failed, ManualPending }

/// <summary>An opening announcement, or the optional "position filled" update when the job closes (doc 07 §2).</summary>
public enum JobPostKind { Opening, Filled }

/// <summary>Background work on a post's text or image.</summary>
public enum PostWorkStatus { None, Pending, Ready, Failed }

/// <summary>
/// A job announcement on one channel (doc 07 §2, doc 02 job_posts). Text and image are made by the Worker (the AI
/// writes the text, the extractor sandbox draws the card) and can be edited. Publishing needs the job's exact Job ID
/// in the text (<see cref="PostRules"/>), checked by the API and again by the Worker.
/// </summary>
public sealed class JobPost : IOrgScoped, IAuditedEntity
{
    public const int MaxErrorLength = 500;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid JobId { get; set; }
    public SocialChannel Channel { get; set; }
    public JobPostKind Kind { get; set; } = JobPostKind.Opening;

    /// <summary>"en", "ar" or "ckb" (Kurdish, Sorani): the text's language and the card's direction.</summary>
    public string Language { get; set; } = "en";

    public JobPostStatus Status { get; set; } = JobPostStatus.Draft;
    public string Content { get; set; } = "";
    public PostWorkStatus TextStatus { get; set; } = PostWorkStatus.None;
    public PostWorkStatus ImageStatus { get; set; } = PostWorkStatus.None;

    /// <summary>The card in the media bucket: {org}/posts/{sha256}.png.</summary>
    public string? ImageKey { get; set; }

    /// <summary>Who wrote the text (rule 5): the model and prompt version, or "template" when no AI was used. Cleared when a person edits it.</summary>
    public string? TextModel { get; set; }
    public string? TextPromptVersion { get; set; }

    public DateTimeOffset? ScheduledAt { get; set; }

    /// <summary>
    /// Set just before the Worker sends the post. Publishing is not idempotent (Facebook and LinkedIn would post
    /// twice), so a run that finds this set after an interruption marks the post Failed instead of sending again.
    /// </summary>
    public DateTimeOffset? SendStartedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? ExternalId { get; set; }
    public string? ExternalUrl { get; set; }
    public string? Error { get; set; }

    /// <summary>Why the last "Write with AI" gave no text (the text already there is kept).</summary>
    public string? TextError { get; set; }

    public Guid? CreatedBy { get; set; }
    public Guid? PublishedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Text, image and schedule can change only before the post goes out.</summary>
    public bool Editable => Status is JobPostStatus.Draft or JobPostStatus.Failed;
}
