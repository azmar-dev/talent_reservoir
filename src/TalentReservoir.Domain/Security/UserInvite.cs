namespace TalentReservoir.Domain.Security;

/// <summary>Single-use invitation (doc 06 §1). Only the SHA-256 of the token is stored.</summary>
public sealed class UserInvite
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public required string Email { get; set; }
    public required string Role { get; set; }
    public string? DisplayName { get; set; }
    public required byte[] TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? CreatedBy { get; set; }

    public bool IsUsableAt(DateTimeOffset now) => UsedAt is null && RevokedAt is null && now < ExpiresAt;
}
