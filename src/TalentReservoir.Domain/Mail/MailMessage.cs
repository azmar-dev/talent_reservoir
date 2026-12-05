using TalentReservoir.Domain.Common;
using TalentReservoir.Domain.Jobs;

namespace TalentReservoir.Domain.Mail;

/// <summary>
/// One message seen in a source mailbox (doc 02 §Mail ingestion). Unique per (source, provider id), so a re-run
/// never adds it twice. The same email delivered to two mailboxes is stored per source; the later copies point
/// at the first one through <see cref="DuplicateOfId"/> and are not processed again (doc 03 §1.4).
/// </summary>
public sealed class MailMessage : IOrgScoped
{
    public const int MaxSubjectLength = 1000;
    public const int MaxSnippetLength = 2000;
    public const int MaxAddressLength = 320;
    public const int MaxNameLength = 200;
    public const int MaxProviderIdLength = 512;
    public const int MaxInternetIdLength = 998;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid SourceId { get; set; }
    public required string ProviderMessageId { get; set; }
    public string? InternetMessageId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string? FromAddress { get; set; }
    public string? FromName { get; set; }
    public string? Subject { get; set; }
    public string? BodyTextSnippet { get; set; }

    /// <summary>The subject reduced to role words (<see cref="Backlog.SubjectKey"/>), for backlog clustering and legacy aliases.</summary>
    public string? SubjectKey { get; set; }

    public Guid? JobId { get; set; }
    public JobMatch JobMatch { get; set; } = JobMatch.None;
    public bool IsBacklog { get; set; }

    /// <summary>File attachments the threat pipeline will fetch (inline images excluded, doc 03 §1.1).</summary>
    public int AttachmentCount { get; set; }

    /// <summary>
    /// False when the attachment list could not be read during sync (e.g. an oversized forwarded email). The
    /// message is stored anyway, so one bad email never blocks a mailbox; the threat pipeline lists it again.
    /// </summary>
    public bool AttachmentsListed { get; set; } = true;

    /// <summary>The first copy of the same email (same internet message id) seen in another source, if any.</summary>
    public Guid? DuplicateOfId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
}
