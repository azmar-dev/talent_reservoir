using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Organizations;

/// <summary>
/// Typed organizations.settings (doc 02 §Tenancy). Everything organization-specific (name shown in UI,
/// colours, careers email, job code prefix) lives here, never in code (CLAUDE.md rule 15).
/// </summary>
public sealed partial record OrgSettings
{
    public BrandingSettings Branding { get; init; } = new();
    public string? CareersEmail { get; init; }
    public string JobCodePrefix { get; init; } = "JOB";
    public string DefaultTimeZone { get; init; } = "UTC";
    public string? DefaultPhoneRegion { get; init; }
    public IReadOnlyList<string> UiLanguages { get; init; } = ["en"];
    public IReadOnlyList<string> CvLanguages { get; init; } = ["en"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static OrgSettings FromJson(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new OrgSettings() : JsonSerializer.Deserialize<OrgSettings>(json, Json) ?? new OrgSettings();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Returns validation errors keyed by field; empty when valid.</summary>
    public IReadOnlyDictionary<string, string> Validate()
    {
        var errors = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(Branding.DisplayName) || Branding.DisplayName.Length > 120)
            errors["branding.displayName"] = "Display name is required (max 120 characters).";
        if (Branding.PrimaryColor is { } p && !HexColor().IsMatch(p))
            errors["branding.primaryColor"] = "Use a hex colour like #1F6FEB.";
        if (Branding.SecondaryColor is { } s && !HexColor().IsMatch(s))
            errors["branding.secondaryColor"] = "Use a hex colour like #1F6FEB.";
        if (Branding.FontFamily is { Length: > 100 })
            errors["branding.fontFamily"] = "Max 100 characters.";
        if (!JobPrefix().IsMatch(JobCodePrefix))
            errors["jobCodePrefix"] = "2–6 letters A–Z.";
        if (!IsKnownTimeZone(DefaultTimeZone))
            errors["defaultTimeZone"] = "Unknown time zone.";
        if (DefaultPhoneRegion is { } r && !Region().IsMatch(r))
            errors["defaultPhoneRegion"] = "Two-letter country code, e.g. IQ.";
        if (CareersEmail is { } e && (e.Length > 254 || !e.Contains('@', StringComparison.Ordinal)))
            errors["careersEmail"] = "Not a valid email address.";
        if (UiLanguages.Count == 0 || UiLanguages.Any(l => !Lang().IsMatch(l)))
            errors["uiLanguages"] = "ISO 639-1 codes, at least one.";
        if (CvLanguages.Count == 0 || CvLanguages.Any(l => !Lang().IsMatch(l)))
            errors["cvLanguages"] = "ISO 639-1 codes, at least one.";
        return errors;
    }

    public static bool IsKnownTimeZone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")] private static partial Regex HexColor();
    [GeneratedRegex("^[A-Z]{2,6}$")] private static partial Regex JobPrefix();
    [GeneratedRegex("^[A-Z]{2}$")] private static partial Regex Region();
    [GeneratedRegex("^[a-z]{2}$")] private static partial Regex Lang();
}

public sealed record BrandingSettings
{
    public string DisplayName { get; init; } = "";
    public string? LogoMediaKey { get; init; }
    public string? PrimaryColor { get; init; }
    public string? SecondaryColor { get; init; }
    public string? FontFamily { get; init; }
}
