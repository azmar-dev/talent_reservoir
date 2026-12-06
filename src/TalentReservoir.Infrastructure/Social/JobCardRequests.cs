using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Social;

namespace TalentReservoir.Infrastructure.Social;

/// <summary>The facts a card shows about a job (a real one, or the sample in the settings preview).</summary>
public sealed record CardJob(string Title, string Code, string? Location, EmploymentType? EmploymentType);

/// <summary>
/// Builds the extractor's card request from the organization's card design (ADR 0025), for posts and for the
/// settings preview alike, so the preview is exactly what a post gets.
/// </summary>
public static class JobCardRequests
{
    public const string FallbackPrimary = "#1F2937"; // the extractor's neutral default (rule 15)

    /// <summary>The colours the card is drawn with: the brand's, or the design's own.</summary>
    public static (string? Primary, string? Accent) Colours(CardDesign design, BrandingSettings branding) =>
        design.UseBrandColors ? (branding.PrimaryColor, branding.AccentColor) : (design.Primary, design.Accent ?? branding.AccentColor);

    /// <summary>
    /// The logo for the surface it sits on: the classic and split layouts put it on the main colour, the banner and
    /// minimal ones on white. The other variant is the fallback, so a single uploaded logo is still used.
    /// </summary>
    public static MediaPurpose[] LogoPreference(CardDesign design, string? primary)
    {
        var onPrimary = design.Layout is "classic" or "split";
        var dark = onPrimary && PostRenderStage.IsDark(primary ?? FallbackPrimary);
        return dark ? [MediaPurpose.LogoDark, MediaPurpose.LogoLight] : [MediaPurpose.LogoLight, MediaPurpose.LogoDark];
    }

    public static JobCardRequest Build(CardDesign design, OrgSettings settings, string orgName, CardJob job, string lang,
        SocialChannel channel, string? logoPngBase64)
    {
        var (w, h) = design.PixelSize(channel);
        var (primary, accent) = Colours(design, settings.Branding);
        var labels = PostRules.CardLabels(lang);
        var words = design.WordsFor(lang);
        var subtitle = string.Join(" · ", new[] { job.Location, job.EmploymentType is { } t ? PostRules.EmploymentTypeLabel(lang, t) : null }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        var name = settings.Branding.DisplayName is { Length: > 0 } dn ? dn : orgName;
        var text = new JobCardText(
            Short(words.Headline ?? labels.Hiring, CardDesign.MaxHeadline), Short(job.Title, 200), Short(subtitle, 200), Short(name, 120),
            labels.JobId, job.Code, labels.Apply, Short(settings.CareersEmail ?? "", 120),
            Short(words.Tagline ?? "", CardDesign.MaxTagline), Short(words.Button ?? "", CardDesign.MaxButton));
        var show = new JobCardShow(design.ShowLogo, design.ShowOrgName, design.ShowDetails, design.ShowTagline, design.ShowHighlights, design.ShowApply);
        var highlights = design.ShowHighlights
            ? design.HighlightsFor(lang).Select(x => new JobCardHighlight(x.Icon, Short(x.Label, CardDesign.MaxHighlightLabel))).ToList()
            : [];
        return new JobCardRequest(lang, w, h, primary, accent, design.ShowLogo ? logoPngBase64 : null, text, design.Layout, show, highlights);
    }

    internal static string Short(string s, int max)
    {
        s = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
