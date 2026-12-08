using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Files;

/// <summary>Where an attachment is in the threat pipeline (doc 01 §3). Later phases add the steps after Extracted.</summary>
public enum AttachmentStatus
{
    Pending,     // discovered, not downloaded yet
    Downloaded,  // bytes in cv-quarantine, type allowed
    Scanned,     // ClamAV said clean
    Extracted,   // sanitized PDF in cv-clean, cv_documents row exists
    Resolved,    // linked to a candidate and an application (doc 03 §5)
    Rejected,    // a definite refusal: see RejectReason (terminal)
    Infected,    // ClamAV found malware; bytes stay in quarantine, never served (terminal)
    Failed,      // retries exhausted; an admin can retry
    Ignored,     // not a CV, and the email has no CV to attach it to (ADR 0027; terminal)
}

/// <summary>Stable codes for <see cref="Attachment.RejectReason"/> (doc 03 §2), shared with the extractor.</summary>
public static class RejectReasons
{
    public const string UnsupportedType = "UnsupportedType";
    public const string MacroEnabled = "MacroEnabled";
    public const string Encrypted = "Encrypted";
    public const string Corrupt = "Corrupt";
    public const string TooLarge = "TooLarge";
    public const string Empty = "Empty";

    /// <summary>ClamAV signature recorded on a file that could not be scanned because it needs a password (ADR 0010).</summary>
    public const string NotScannableSignature = "NotScannable.Encrypted";

    /// <summary>Set by us, not the extractor: a document that is not a CV, in an email with no CV (ADR 0027).</summary>
    public const string NotCv = "NotCv";

    /// <summary>Set by us: a letter or certificate whose email's CV is under an identity conflict; placed again by hand (ADR 0027).</summary>
    public const string CvDisputed = "CvDisputed";

    /// <summary>Set by us: the sender was blocked as a security risk while this file was on its way (ADR 0028).</summary>
    public const string BlockedSender = "BlockedSender";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        { UnsupportedType, MacroEnabled, Encrypted, Corrupt, TooLarge, Empty };
}

/// <summary>One attachment occurrence inside a message (doc 02 §Files). Unique per (message, provider attachment id).</summary>
public sealed class Attachment : IOrgScoped
{
    public const int MaxProviderIdLength = 4096;
    public const int MaxFileNameLength = 255;
    public const int MaxMimeLength = 127;
    public const int MaxErrorLength = 500;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid MessageId { get; set; }

    /// <summary>The mail provider's opaque id (Graph: attachment path through attached emails).</summary>
    public required string ProviderAttachmentId { get; set; }
    public byte[]? FileSha256 { get; set; }
    public string? FileName { get; set; }
    public string? DeclaredMime { get; set; }
    public long DeclaredSize { get; set; }
    public bool Nested { get; set; }

    public AttachmentStatus Status { get; set; } = AttachmentStatus.Pending;
    public string? RejectReason { get; set; }

    /// <summary>A safe, admin-facing message (no file content, no secrets).</summary>
    public string? Error { get; set; }
    public Guid? DocumentId { get; set; }

    /// <summary>Set when an admin acknowledged the infected-file alert.</summary>
    public DateTimeOffset? AlertAcknowledgedAt { get; set; }
    public Guid? AlertAcknowledgedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public static string? Truncate(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];
}
