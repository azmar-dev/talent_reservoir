namespace TalentReservoir.Domain.Security;

/// <summary>
/// A server-side sign-in session (doc 06 §4). The auth cookie carries only its id; every request checks
/// that it is not revoked and not past its absolute lifetime. Step-up re-authentication is recorded here.
/// Identity/security table: not tenant-filtered, always looked up by id or user id (ADR 0006).
/// </summary>
public sealed class UserSession
{
    public static readonly TimeSpan SlidingLifetime = TimeSpan.FromHours(8);
    public static readonly TimeSpan AbsoluteLifetime = TimeSpan.FromHours(12);
    public static readonly TimeSpan StepUpLifetime = TimeSpan.FromMinutes(10);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid UserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public string? Ip { get; set; }
    public string? UserAgent { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }
    public DateTimeOffset? StepUpAt { get; set; }

    public bool IsActiveAt(DateTimeOffset now) =>
        RevokedAt is null && now - CreatedAt < AbsoluteLifetime && now - LastSeenAt < SlidingLifetime;

    public bool HasStepUpAt(DateTimeOffset now) => StepUpAt is { } at && now - at < StepUpLifetime && now >= at;

    public void Revoke(DateTimeOffset now, string reason)
    {
        if (RevokedAt is not null) return;
        RevokedAt = now;
        RevokedReason = reason;
    }
}
