namespace TalentReservoir.Domain.Messaging;

/// <summary>
/// Outbox row for system email (invites, resets, notifications). Written by the API in the same
/// transaction as the change that triggers it; sent by the Worker (ADR 0003). The rendered body
/// (which can contain single-use links) is cleared once the message is sent.
/// </summary>
public sealed class SystemEmail
{
    public const int MaxAttempts = 6;

    public Guid Id { get; set; }
    public Guid? OrgId { get; set; }
    public required string Kind { get; set; }
    public required string ToAddress { get; set; }
    public required string Subject { get; set; }
    public string? TextBody { get; set; }
    public string? HtmlBody { get; set; }
    public SystemEmailStatus Status { get; set; } = SystemEmailStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}

public enum SystemEmailStatus
{
    Pending,
    Sent,
    Failed,
}
