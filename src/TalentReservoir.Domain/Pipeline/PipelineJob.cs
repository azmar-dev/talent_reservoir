using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Pipeline;

public enum PipelineJobStatus { Pending, Running, Done, Failed }

/// <summary>Job kinds; each is a stage with its own worker count (doc 01 §3).</summary>
public static class PipelineKinds
{
    /// <summary>List a message's attachments and create attachment rows (entity: mail message).</summary>
    public const string MessageAttachments = "message.attachments";

    /// <summary>Stream one attachment into cv-quarantine, hash it, check its type (entity: attachment).</summary>
    public const string AttachmentFetch = "attachment.fetch";

    /// <summary>ClamAV INSTREAM (entity: attachment).</summary>
    public const string AttachmentScan = "attachment.scan";

    /// <summary>Extractor sandbox: text and sanitized PDF, then cv_documents (entity: attachment).</summary>
    public const string AttachmentExtract = "attachment.extract";

    /// <summary>Dedup and candidate resolution, then the application (entity: attachment, doc 03 §5).</summary>
    public const string AttachmentResolve = "attachment.resolve";

    /// <summary>CV, supporting or business document: local rules, then a quick AI check (ADR 0027).</summary>
    public const string DocumentClassify = "document.classify";

    /// <summary>LLM extraction of a new document (entity: cv document, doc 04 §4). Waits while no provider is configured.</summary>
    public const string DocumentLlmExtract = "document.llm_extract";

    /// <summary>Rebuild a candidate's profile rows from the primary document's extraction (entity: candidate).</summary>
    public const string CandidateProfile = "candidate.profile";

    /// <summary>Score one application against its job's rubric (entity: application, doc 04 §6).</summary>
    public const string ApplicationScore = "application.score";

    /// <summary>Queue re-scoring of a job's applications after a rubric change (entity: job).</summary>
    public const string JobRescore = "job.rescore";

    /// <summary>Admin → AI "Test" (entity: llm provider).</summary>
    public const string LlmProviderTest = "llm.provider_test";

    /// <summary>Admin → Search "Rebuild": rewrite the org's documents in the index (entity: organization, doc 05 §4).</summary>
    public const string SearchReindex = "search.reindex";

    /// <summary>The <c>reindex</c> CLI: rebuild every org into a new index and swap it in (entity: none, doc 05 §4).</summary>
    public const string SearchRebuildAll = "search.rebuild_all";

    /// <summary>Backlog AI attribution of an unassigned backlog application (doc 03 §7, entity: application).</summary>
    public const string ApplicationAttribute = "application.attribute";

    /// <summary>Exchange an OAuth code (or a chosen Facebook Page) for tokens (entity: social account, ADR 0017).</summary>
    public const string SocialConnect = "social.connect";

    /// <summary>Daily health check of a connected channel; LinkedIn token refresh (entity: social account, doc 07 §3).</summary>
    public const string SocialCheck = "social.check";

    /// <summary>Write a job post's text with the AI, or the fixed template (entity: job post, doc 07 §2).</summary>
    public const string PostWrite = "post.write";

    /// <summary>Have the extractor draw a job post's card image (entity: job post, ADR 0017).</summary>
    public const string PostRender = "post.render";

    /// <summary>Publish a job post to its channel. Never retried after the request was sent (entity: job post).</summary>
    public const string PostPublish = "post.publish";

    /// <summary>"Write with AI" on the job form: draft a description and requirements (entity: job text draft).</summary>
    public const string JobTextDraft = "job.text_draft";
    public const string CardPreview = "social.card_preview";

    /// <summary>Delete an erased candidate's file bytes and write the erasure journal (entity: erasure_log row, doc 06 §8).</summary>
    public const string ErasureFiles = "erasure.files";

    public static readonly IReadOnlyList<string> All =
    [
        MessageAttachments, AttachmentFetch, AttachmentScan, AttachmentExtract, DocumentClassify, AttachmentResolve, DocumentLlmExtract,
        CandidateProfile, ApplicationScore, JobRescore, LlmProviderTest, SearchReindex, SearchRebuildAll, ApplicationAttribute,
        SocialConnect, SocialCheck, PostWrite, PostRender, PostPublish, ErasureFiles, JobTextDraft, CardPreview,
    ];

    /// <summary>
    /// The stages historical mail goes through. At backlog priority they wait until the org's backlog import runs
    /// (ADR 0015); profile, scoring and re-scoring are not held (no backlog cost, and rubric changes must apply).
    /// </summary>
    public static readonly IReadOnlySet<string> BacklogHeld = new HashSet<string>(StringComparer.Ordinal)
    {
        MessageAttachments, AttachmentFetch, AttachmentScan, AttachmentExtract, AttachmentResolve, DocumentClassify, DocumentLlmExtract, ApplicationAttribute,
    };
}

/// <summary>Live mail before backlog import, so historical CVs never delay new ones (doc 03 §7).</summary>
public static class PipelinePriority
{
    public const short Live = 0;
    public const short Backlog = 1;
}

/// <summary>
/// A queued stage for one entity (doc 02 §Pipeline). Claimed with FOR UPDATE SKIP LOCKED; at most one Pending or
/// Running job per (kind, entity), so enqueueing twice is a no-op (rule 10).
/// </summary>
public sealed class PipelineJob : IOrgScoped
{
    public const int MaxAttempts = 6;
    public const int MaxErrorLength = 500;
    public const int MaxLockedByLength = 100;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public required string Kind { get; set; }
    public Guid EntityId { get; set; }
    public string? Payload { get; set; }
    public short Priority { get; set; }
    public PipelineJobStatus Status { get; set; } = PipelineJobStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset RunAfter { get; set; }
    public string? LockedBy { get; set; }
    public DateTimeOffset? LockedAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>Exponential backoff after a failed attempt: 1, 2, 4, 8, 16 minutes, at most 30.</summary>
    public static TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromMinutes(Math.Min(30, Math.Pow(2, Math.Max(0, attempts - 1))));
}
