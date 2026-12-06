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

    /// <summary>Monthly AI spend cap in USD (doc 04 §2); null = no cap. When reached, live mail continues and backlog
    /// AI work waits for the next month.</summary>
    public decimal? AiMonthlyBudgetUsd { get; init; }

    /// <summary>Also replace current employers with [EMPLOYER_n] for TrainingAllowed providers (doc 04 §3.3).</summary>
    public bool AiStrictRedaction { get; init; }

    /// <summary>When a job with published posts closes, post a short "position filled" update (doc 07 §2). Off by default.</summary>
    public bool SocialAnnounceFilled { get; init; }

    /// <summary>How job post images look (ADR 0025).</summary>
    public Social.CardDesign SocialCard { get; init; } = new();

    /// <summary>What happens to stored files as they age (doc 03 §8). Data in the database is never removed by it.</summary>
    public Files.FileLifecycleSettings FileLifecycle { get; init; } = new();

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
        Branding.Validate(errors);
        if (!JobPrefix().IsMatch(JobCodePrefix))
            errors["jobCodePrefix"] = "2–6 letters A–Z.";
        if (!IsKnownTimeZone(DefaultTimeZone))
            errors["defaultTimeZone"] = "Unknown time zone.";
        if (DefaultPhoneRegion is { } r && !Region().IsMatch(r))
            errors["defaultPhoneRegion"] = "Two-letter country code, e.g. IQ.";
        if (CareersEmail is { } e && !IsEmail(e))
            errors["careersEmail"] = "Not a valid email address.";
        if (UiLanguages.Count == 0 || UiLanguages.Any(l => !Lang().IsMatch(l)))
            errors["uiLanguages"] = "ISO 639-1 codes, at least one.";
        if (CvLanguages.Count == 0 || CvLanguages.Any(l => !Lang().IsMatch(l)))
            errors["cvLanguages"] = "ISO 639-1 codes, at least one.";
        if (AiMonthlyBudgetUsd is < 0 or > 1_000_000)
            errors["aiMonthlyBudgetUsd"] = "0 to 1,000,000 USD, or empty for no cap.";
        FileLifecycle.Validate(errors);
        if (SocialCard is null) errors["socialCard"] = "The post image design must be an object.";
        else SocialCard.Validate(errors);
        return errors;
    }

    /// <summary>One plain address (no display name, no line breaks): it is printed on posts and may reach mail headers.</summary>
    public static bool IsEmail(string value) =>
        value.Length <= 254 && !value.Any(char.IsControl)
        && System.Net.Mail.MailAddress.TryCreate(value, out var parsed) && parsed.Address == value && parsed.DisplayName.Length == 0;

    public static bool IsKnownTimeZone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")] internal static partial Regex HexColor();
    [GeneratedRegex(@"^[A-Z]{2,6}\z")] internal static partial Regex JobPrefix();
    [GeneratedRegex("^[A-Z]{2}$")] private static partial Regex Region();
    [GeneratedRegex("^[a-z]{2}$")] private static partial Regex Lang();
}

/// <summary>
/// How the app looks for this organization (ADR 0007). All optional: unset values fall back to the
/// product's neutral theme. Logos are media assets (see <c>MediaAsset</c>), not settings.
/// Fonts are keys from a bundled, open-licence list; never free text (no CSS or remote fonts).
/// </summary>
public sealed record BrandingSettings
{
    public static readonly IReadOnlyList<string> Fonts = ["system", "inter", "noto-sans", "vazirmatn", "noto-kufi-arabic", "jetbrains-mono"];
    public static readonly IReadOnlyList<string> CornerStyles = ["square", "soft", "round"];
    public static readonly IReadOnlyList<string> HeaderStyles = ["plain", "brand"];
    public static readonly IReadOnlyList<string> Modes = ["light", "dark", "system"];

    public string DisplayName { get; init; } = "";

    /// <summary>Main brand colour: buttons, links, the brand header.</summary>
    public string? PrimaryColor { get; init; }

    /// <summary>Highlight colour: focus rings, the active navigation marker, one highlight per view.</summary>
    public string? AccentColor { get; init; }

    /// <summary>Background in dark mode.</summary>
    public string? DarkSurfaceColor { get; init; }

    /// <summary>Secondary text.</summary>
    public string? MutedColor { get; init; }

    public string HeadingFont { get; init; } = "system";
    public string BodyFont { get; init; } = "system";
    public string CornerStyle { get; init; } = "soft";
    public string HeaderStyle { get; init; } = "plain";

    /// <summary>Appearance for users who have not chosen one themselves.</summary>
    public string DefaultMode { get; init; } = "light";

    internal void Validate(Dictionary<string, string> errors)
    {
        Color(errors, "branding.primaryColor", PrimaryColor);
        Color(errors, "branding.accentColor", AccentColor);
        Color(errors, "branding.darkSurfaceColor", DarkSurfaceColor);
        Color(errors, "branding.mutedColor", MutedColor);
        OneOf(errors, "branding.headingFont", HeadingFont, Fonts);
        OneOf(errors, "branding.bodyFont", BodyFont, Fonts);
        OneOf(errors, "branding.cornerStyle", CornerStyle, CornerStyles);
        OneOf(errors, "branding.headerStyle", HeaderStyle, HeaderStyles);
        OneOf(errors, "branding.defaultMode", DefaultMode, Modes);
    }

    private static void Color(Dictionary<string, string> errors, string key, string? value)
    {
        if (value is not null && !OrgSettings.HexColor().IsMatch(value))
            errors[key] = "Use a hex colour like #1F6FEB.";
    }

    private static void OneOf(Dictionary<string, string> errors, string key, string? value, IReadOnlyList<string> allowed)
    {
        if (value is null || !allowed.Contains(value, StringComparer.Ordinal))
            errors[key] = $"One of: {string.Join(", ", allowed)}.";
    }
}
