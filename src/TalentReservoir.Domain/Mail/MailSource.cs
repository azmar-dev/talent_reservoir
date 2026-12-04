using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Mail;

/// <summary>
/// A mailbox the Worker reads CVs from (doc 03 §1). Read-only: the app never deletes, moves or marks messages
/// (rule 6). Credentials are encrypted with Data Protection and only decrypted in the Worker (ADR 0003).
/// </summary>
public sealed class MailSource : IOrgScoped, IAuditedEntity
{
    public const int MaxNameLength = 100;
    public const int MaxFolderLength = 200;
    public const int MaxErrorLength = 500;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public required string Name { get; set; }
    public MailSourceKind Kind { get; set; }
    public required string Address { get; set; }
    public string Folder { get; set; } = "Inbox";
    public bool Enabled { get; set; }

    /// <summary>
    /// Non-secret provider settings (Graph: directory/tenant id and application/client id). Kept apart from the
    /// secret so the API can show and change them without decrypting anything (ADR 0003).
    /// </summary>
    public string? TenantId { get; set; }
    public string? ClientId { get; set; }

    /// <summary>The secret part of the credentials (client secret or certificate), Data Protection ciphertext.
    /// Never returned by the API and only decrypted in the Worker.</summary>
    public byte[] ConfigEncrypted { get; set; } = [];

    /// <summary>
    /// Bumped whenever the mailbox, folder or credentials change. The Worker's writes are conditional on it, so a
    /// sync that started before the change cannot store the old mailbox's position (concurrency token).
    /// </summary>
    public int ConfigVersion { get; set; } = 1;

    /// <summary>Non-secret description of the credential for the UI, e.g. "Certificate 1A2B…, expires 2027-05-01".</summary>
    public string? CredentialSummary { get; set; }

    /// <summary>Provider sync position (Graph delta/next link, Gmail historyId, IMAP UIDVALIDITY + UID) as JSON.</summary>
    public string? SyncState { get; set; }

    public MailSourceMode Mode { get; set; } = MailSourceMode.Both;

    /// <summary>Set when the source is first enabled. Older messages go through backlog attribution (doc 03 §7).</summary>
    public DateTimeOffset? BackfillBefore { get; set; }

    public DateTimeOffset? NextSyncAt { get; set; }
    public DateTimeOffset? SyncLeaseUntil { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
    public int ConsecutiveFailures { get; set; }

    public MailSourceTestStatus TestStatus { get; set; } = MailSourceTestStatus.None;
    public string? TestMessage { get; set; }
    public DateTimeOffset? TestRequestedAt { get; set; }
    public DateTimeOffset? TestCompletedAt { get; set; }
    public DateTimeOffset? TestLeaseUntil { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Enabling needs a connection test that succeeded after the last change to the settings (ADR 0009).</summary>
    public bool CanEnable => TestStatus == MailSourceTestStatus.Succeeded;

    /// <summary>Whether a message belongs to this source's mode, and whether it is backlog (doc 03 §1.4, §7).</summary>
    public static (bool Keep, bool IsBacklog) Classify(MailSourceMode mode, DateTimeOffset? backfillBefore, DateTimeOffset receivedAt)
    {
        var backlog = backfillBefore is { } cut && receivedAt < cut;
        var keep = mode switch
        {
            MailSourceMode.Live => !backlog,
            MailSourceMode.Backfill => backlog,
            _ => true,
        };
        return (keep, backlog);
    }

    /// <summary>Next poll after a failure: 1, 2, 4 … minutes, at most 30.</summary>
    public static TimeSpan RetryDelay(int consecutiveFailures, TimeSpan interval)
    {
        if (consecutiveFailures <= 0) return interval;
        var minutes = Math.Min(30, Math.Pow(2, Math.Min(consecutiveFailures - 1, 5)));
        return TimeSpan.FromMinutes(Math.Max(minutes, interval.TotalMinutes));
    }
}

public enum MailSourceKind
{
    Graph,
    Gmail,
    Imap,
}

/// <summary>Which messages to take, relative to <see cref="MailSource.BackfillBefore"/>.</summary>
public enum MailSourceMode
{
    /// <summary>Only messages received after the source was connected.</summary>
    Live,

    /// <summary>Only the historical messages (backlog import).</summary>
    Backfill,

    /// <summary>Both (default).</summary>
    Both,
}

public enum MailSourceTestStatus
{
    None,
    Pending,
    Succeeded,
    Failed,
}
