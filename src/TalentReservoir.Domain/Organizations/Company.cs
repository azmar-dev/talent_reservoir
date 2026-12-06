using System.Text.Json;
using System.Text.Json.Serialization;
using TalentReservoir.Domain.Common;
using TalentReservoir.Domain.Social;

namespace TalentReservoir.Domain.Organizations;

/// <summary>
/// A company inside the organization's group (ADR 0026). The candidate pool, mailboxes and users belong to the group;
/// a job belongs to the group or to one company. A company has its own Job ID prefix and, optionally, its own name on
/// posts, colours, careers email, logos, post image design and social pages; what it leaves unset comes from the group.
/// </summary>
public sealed class Company : IOrgScoped, IAuditedEntity
{
    public const int MaxNameLength = 120;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public required string Name { get; set; }

    /// <summary>2–6 capitals, unique in the organization and different from the group's prefix. New jobs use it; jobs
    /// keep the prefix they were made with.</summary>
    public required string JobCodePrefix { get; set; }

    public string SettingsJson { get; set; } = "{}";

    /// <summary>An archived company keeps its jobs and history but gets no new jobs.</summary>
    public bool Archived { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>The company's own values; null means "the group's".</summary>
public sealed record CompanySettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The name on posts and images; empty uses the company's name.</summary>
    public string? DisplayName { get; init; }
    public string? PrimaryColor { get; init; }
    public string? AccentColor { get; init; }
    public string? CareersEmail { get; init; }

    /// <summary>Its own post image design; null uses the group's.</summary>
    public CardDesign? SocialCard { get; init; }

    public static CompanySettings FromJson(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new CompanySettings() : JsonSerializer.Deserialize<CompanySettings>(json, Json) ?? new CompanySettings();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public void Validate(Dictionary<string, string> errors)
    {
        if (DisplayName is { } d && (d.Length > Company.MaxNameLength || d.Any(char.IsControl)))
            errors["displayName"] = $"One line, at most {Company.MaxNameLength} characters.";
        foreach (var (key, value) in new[] { ("primaryColor", PrimaryColor), ("accentColor", AccentColor) })
            if (value is not null && !OrgSettings.HexColor().IsMatch(value)) errors[key] = "Use a hex colour like #1F6FEB.";
        if (CareersEmail is { } e && !OrgSettings.IsEmail(e)) errors["careersEmail"] = "Not a valid email address.";
        SocialCard?.Validate(errors);
    }
}

/// <summary>
/// What the public sees for a job's owner: the company's values over the group's (ADR 0026). For a group-wide job
/// (no company) it is the group's own.
/// </summary>
public sealed record PublicBrand(string DisplayName, string? PrimaryColor, string? AccentColor, string? CareersEmail, CardDesign SocialCard, Guid? CompanyId)
{
    public static PublicBrand Of(OrgSettings group, string orgName, Company? company)
    {
        var groupName = string.IsNullOrWhiteSpace(group.Branding.DisplayName) ? orgName : group.Branding.DisplayName;
        if (company is null) return new(groupName, group.Branding.PrimaryColor, group.Branding.AccentColor, group.CareersEmail, group.SocialCard, null);
        var own = CompanySettings.FromJson(company.SettingsJson);
        return new(
            string.IsNullOrWhiteSpace(own.DisplayName) ? company.Name : own.DisplayName,
            own.PrimaryColor ?? group.Branding.PrimaryColor,
            own.AccentColor ?? group.Branding.AccentColor,
            own.CareersEmail ?? group.CareersEmail,
            own.SocialCard ?? group.SocialCard,
            company.Id);
    }

    /// <summary>The settings with this brand in place of the group's, for code that reads OrgSettings.</summary>
    public OrgSettings Apply(OrgSettings group) => group with
    {
        Branding = group.Branding with { DisplayName = DisplayName, PrimaryColor = PrimaryColor, AccentColor = AccentColor },
        CareersEmail = CareersEmail,
        SocialCard = SocialCard,
    };
}
