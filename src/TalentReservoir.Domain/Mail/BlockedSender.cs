using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Mail;

/// <summary>
/// A sender whose emails the app no longer takes in (ADR 0028). Set only when an Admin erases candidates for
/// <c>SecurityRisk</c>; the source mailbox is never changed (rule 6). Kept with the email that caused it, so the
/// Admin → Blocked senders page can show why, and an Admin can unblock it.
/// </summary>
public sealed class BlockedSender : IOrgScoped
{
    public const int MaxFiles = 20;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }

    /// <summary>Lower case, as <see cref="Normalize"/> gives it.</summary>
    public required string Address { get; set; }

    // The email that caused the block (its candidate was erased; this is what remains of it).
    public string? CauseSubject { get; set; }
    public DateTimeOffset? CauseReceivedAt { get; set; }
    public string[] CauseFiles { get; set; } = [];
    public string? CauseCandidateCode { get; set; }

    /// <summary>When an email from this sender was last skipped (skipped emails are not stored, so there is no count).</summary>
    public DateTimeOffset? LastSkippedAt { get; set; }

    public DateTimeOffset BlockedAt { get; set; }
    public Guid? BlockedBy { get; set; }

    public static string Normalize(string address) => address.Trim().ToLowerInvariant();
}
