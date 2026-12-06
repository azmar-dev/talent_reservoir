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

    /// <summary>IMAP (ADR 0022): server host name or address, port and TLS mode. Null for other kinds.</summary>
    public string? ImapHost { get; set; }
    public int? ImapPort { get; set; }
    public ImapSecurity? ImapSecurity { get; set; }

    /// <summary>IMAP sign-in name when it differs from <see cref="Address"/> (null: the address).</summary>
    public string? ImapUsername { get; set; }

    /// <summary>
    /// IMAP: SHA-256 of a server certificate the admin chose to trust (self-signed, or an internal CA), uppercase hex.
    /// When set, only that exact certificate is accepted; when null, the system's trust applies.
    /// </summary>
    public string? ImapCertificatePin { get; set; }

    /// <summary>IMAP: the SHA-256 of the certificate the server presented when the last test failed on trust, for the UI.</summary>
    public string? ImapSeenCertificate { get; set; }

    public const int MaxHostLength = 253;
    public const int MaxUsernameLength = 255;
    public const int FingerprintLength = 64;

    /// <summary>How the source signs in (Graph: app credentials; Gmail: service account or OAuth consent).</summary>
    public MailAuthMethod AuthMethod { get; set; } = MailAuthMethod.AppCredentials;

    /// <summary>
    /// A Google OAuth consent in progress (ADR 0019): the SHA-256 of its single-use state, who started it and until
    /// when it is valid. The PKCE verifier and, once returned, the authorization code are in
    /// <see cref="AuthPendingEncrypted"/>; the Worker exchanges the code during the next connection test.
    /// </summary>
    public byte[]? AuthStateHash { get; set; }
    public DateTimeOffset? AuthStateExpiresAt { get; set; }
    public Guid? AuthStateUserId { get; set; }
    public byte[]? AuthPendingEncrypted { get; set; }

    /// <summary>How long an admin has to complete the Google consent.</summary>
    public static readonly TimeSpan AuthorizeLifetime = TimeSpan.FromMinutes(15);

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

/// <summary>How an IMAP connection is secured: TLS from the start (port 993) or STARTTLS (port 143). Never plain.</summary>
public enum ImapSecurity
{
    Tls,
    StartTls,
}

/// <summary>How a mail source authenticates (doc 03 §1).</summary>
public enum MailAuthMethod
{
    /// <summary>Microsoft Graph client credentials (certificate or client secret).</summary>
    AppCredentials,

    /// <summary>Google Workspace service account with domain-wide delegation, impersonating the mailbox.</summary>
    ServiceAccount,

    /// <summary>Google OAuth consent given once by an admin; a refresh token is kept (personal Gmail, or Workspace).</summary>
    OAuthConsent,

    /// <summary>IMAP user name and (app) password.</summary>
    Password,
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
