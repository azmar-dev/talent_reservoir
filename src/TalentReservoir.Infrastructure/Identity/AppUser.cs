using Microsoft.AspNetCore.Identity;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// An account. The user name is the email address (doc 06 §1). Carries OrgId but is not tenant-filtered:
/// sign-in happens before a tenant is known and emails are unique across orgs (ADR 0006). Admin queries
/// over users always filter by org through <see cref="UserDirectory"/>.
/// </summary>
public sealed class AppUser : IdentityUser<Guid>
{
    public Guid OrgId { get; set; }
    public string DisplayName { get; set; } = "";
    public string? TimeZone { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
}

public sealed class AppRole : IdentityRole<Guid>
{
    public AppRole() { }

    public AppRole(Guid id, string name)
    {
        Id = id;
        Name = name;
        NormalizedName = name.ToUpperInvariant();
        ConcurrencyStamp = id.ToString("N");
    }
}

/// <summary>Claim types issued in the auth cookie.</summary>
public static class AppClaims
{
    public const string OrgId = "org_id";
    public const string SessionId = "sid";
    public const string DisplayName = "display_name";
    /// <summary>"1" when the user has completed authenticator enrolment.</summary>
    public const string MfaEnrolled = "mfa_enrolled";
}
