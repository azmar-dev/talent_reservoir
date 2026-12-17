using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Messaging;

/// <summary>
/// How an organization's system email (invites, resets, security notices) is sent (ADR 0029). One row per org, set on
/// Admin → System email. The secret (Graph client secret or SMTP password) is encrypted with Data Protection: the API
/// only encrypts it, only the Worker decrypts it (ADR 0003). No row, or <see cref="EmailTransport.ServerDefault"/>,
/// means the server's own setting (TALENT_RESERVOIR_EMAIL_TRANSPORT: SMTP without credentials, e.g. Mailpit or a relay).
/// </summary>
public sealed class EmailSettings : IOrgScoped
{
    public const int MaxHostLength = 253;
    public const int MaxAddressLength = 320;
    public const int MaxIdLength = 255;
    public const int MaxUsernameLength = 320;
    public const int MaxSecretLength = 1024;
    public const int MaxMessageLength = 500;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }

    public EmailTransport Transport { get; set; } = EmailTransport.ServerDefault;

    /// <summary>The address mail comes from: the Graph mailbox that sends, or the SMTP "From".</summary>
    public string? FromAddress { get; set; }

    public string? GraphTenantId { get; set; }
    public string? GraphClientId { get; set; }

    public string? SmtpHost { get; set; }
    public int? SmtpPort { get; set; }
    public SmtpSecurity SmtpSecurity { get; set; } = SmtpSecurity.StartTls;
    public string? SmtpUsername { get; set; }

    /// <summary>Data Protection ciphertext of the Graph client secret or the SMTP password. Never returned by the API.</summary>
    public byte[]? SecretEncrypted { get; set; }
    public DateTimeOffset? SecretUpdatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }

    // "Send test email": requested in the API, sent by the Worker to the requesting admin's own address.
    public EmailTestStatus TestStatus { get; set; } = EmailTestStatus.None;
    public DateTimeOffset? TestRequestedAt { get; set; }
    public Guid? TestRequestedBy { get; set; }
    public DateTimeOffset? TestCompletedAt { get; set; }
    public string? TestMessage { get; set; }
    public DateTimeOffset? TestLeaseUntil { get; set; }
}

public enum EmailTransport
{
    /// <summary>The server's own setting from .env (or none).</summary>
    ServerDefault,
    /// <summary>Microsoft Graph sendMail, app-only (client credentials) from one mailbox.</summary>
    Graph,
    Smtp,
}

public enum SmtpSecurity
{
    StartTls,
    SslOnConnect,
    /// <summary>Development only (refused in the API and the Worker elsewhere).</summary>
    None,
}

public enum EmailTestStatus
{
    None,
    Pending,
    Succeeded,
    Failed,
}
