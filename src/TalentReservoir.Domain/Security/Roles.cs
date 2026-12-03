namespace TalentReservoir.Domain.Security;

/// <summary>The three roles (doc 06 §6). A user has exactly one.</summary>
public static class Roles
{
    public const string Admin = "Admin";
    public const string Recruiter = "Recruiter";
    public const string HiringManager = "HiringManager";

    public static readonly IReadOnlyList<string> All = [Admin, Recruiter, HiringManager];

    public static bool IsValid(string? role) => role is not null && All.Contains(role, StringComparer.Ordinal);
}
