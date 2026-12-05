using System.Text.RegularExpressions;

namespace TalentReservoir.Infrastructure.Configuration;

/// <summary>
/// Facebook Graph and LinkedIn endpoints (doc 07, ADR 0017). Only the Worker calls the APIs (ADR 0003); the API only
/// builds the authorization links from the dialog addresses. LinkedIn's API is off until the organization's app is
/// approved for the Community Management API: until then LinkedIn is ManualOnly (TALENT_RESERVOIR_LINKEDIN_API=true
/// turns it on).
/// </summary>
public sealed partial record SocialSettings
{
    public Uri FacebookGraphUrl { get; init; } = new("https://graph.facebook.com/");
    public Uri FacebookDialogUrl { get; init; } = new("https://www.facebook.com/");
    public string FacebookGraphVersion { get; init; } = "v23.0";
    public Uri LinkedInApiUrl { get; init; } = new("https://api.linkedin.com/");
    public Uri LinkedInAuthUrl { get; init; } = new("https://www.linkedin.com/");

    /// <summary>LinkedIn-Version header, YYYYMM. LinkedIn retires versions after about a year: raise it with the deployment.</summary>
    public string LinkedInVersion { get; init; } = "202510";
    public bool LinkedInApiEnabled { get; init; }

    public static bool IsGraphVersion(string v) => GraphVersion().IsMatch(v);
    public static bool IsLinkedInVersion(string v) => LinkedInVersionPattern().IsMatch(v);

    [GeneratedRegex(@"^v\d{1,2}\.\d$")]
    private static partial Regex GraphVersion();

    [GeneratedRegex(@"^20\d{2}(0[1-9]|1[0-2])$")]
    private static partial Regex LinkedInVersionPattern();
}
