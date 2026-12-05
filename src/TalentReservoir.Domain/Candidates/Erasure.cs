using System.Security.Cryptography;
using System.Text;
using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Candidates;

/// <summary>
/// erasure_log (doc 06 §8): what one "erase candidate" removed, as IDs and hashes only (no PII). It is re-applied
/// after any restore, so an erased person never comes back from a backup, and it is also written to a journal outside
/// the database by the Worker (a restored database can be older than the erasure).
/// </summary>
public sealed class ErasureEntry : IOrgScoped
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    /// <summary>The erased candidate and any duplicates merged into it.</summary>
    public Guid[] CandidateIds { get; set; } = [];
    /// <summary>Candidate codes (C-000123), for the audit trail: not personal data.</summary>
    public string[] CandidateCodes { get; set; } = [];
    /// <summary>Files whose bytes were removed (originals and safe PDFs no other candidate uses).</summary>
    public byte[][] FileSha256s { get; set; } = [];
    /// <summary>Emails removed because they carried only this person's CVs (row IDs survive a restore).</summary>
    public Guid[] MessageIds { get; set; } = [];
    /// <summary><see cref="Erasure.MessageKey"/> of every email that delivered only this person's CVs.</summary>
    public byte[][] MessageKeys { get; set; } = [];
    public DateTimeOffset ErasedAt { get; set; }
    public Guid? ErasedBy { get; set; }
    /// <summary>When the Worker finished deleting the file bytes and wrote the journal line.</summary>
    public DateTimeOffset? FilesDeletedAt { get; set; }
}

/// <summary>An email that must never be taken in again (it delivered an erased person's CV), by key only.</summary>
public sealed class ErasedMessage : IOrgScoped
{
    public Guid OrgId { get; set; }
    public required byte[] Key { get; set; }
    public Guid ErasureId { get; set; }
}

public static class Erasure
{
    /// <summary>Backups keep data up to this long (doc 09 §4: 12 monthly dumps); shown in the confirmation dialog.</summary>
    public const int BackupRetentionMonths = 12;
    public const int MaxReasonLength = 500;
    public const string Placeholder = "[erased]";

    /// <summary>Stable key of a stored email: its mailbox and the provider's id, hashed (no address or subject).</summary>
    public static byte[] MessageKey(Guid sourceId, string providerMessageId) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{sourceId:N}\n{providerMessageId}"));

    /// <summary>
    /// Mailbox-independent key of a stored email (security review P11 M3): its Internet Message-ID and sender, as the
    /// syncer recognises copies (doc 03 §1.4), hashed. Stops the same email coming back through another mailbox, a
    /// mailbox that had not synced it yet, or a source added later.
    /// </summary>
    public static byte[] CopyKey(string internetMessageId, string? fromAddress) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"copy\n{internetMessageId}\n{(fromAddress ?? "").ToUpperInvariant()}"));
}
