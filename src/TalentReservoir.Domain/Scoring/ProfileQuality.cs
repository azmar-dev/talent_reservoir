using System.Globalization;
using TalentReservoir.Domain.Candidates;

namespace TalentReservoir.Domain.Scoring;

/// <summary>
/// The job-independent <c>general_quality_score</c> 0–100 (doc 04 §5), deterministic, no LLM: contact (10), dated
/// experience (25), education (15), at least 5 skills (15), certifications (5), languages (5), sane text length (10),
/// recency of the last role (15). Used for reservoir sorting.
/// </summary>
public static class ProfileQuality
{
    public static int Score(CvProfile profile, bool hasContact, int textLength, DateTimeOffset now)
    {
        var score = 0;
        if (hasContact) score += 10;
        var dated = profile.Experience.Count(e => e.Start is not null);
        score += dated switch { 0 => 0, 1 => 15, _ => 25 };
        if (profile.Education.Count > 0) score += 15;
        score += profile.Skills.Count >= 5 ? 15 : profile.Skills.Count * 3;
        if (profile.Certifications.Count > 0) score += 5;
        if (profile.Languages.Count > 0) score += 5;
        if (textLength is >= 800 and <= 40_000) score += 10;
        else if (textLength is >= 300) score += 5;
        score += Recency(profile, now);
        return Math.Clamp(score, 0, 100);
    }

    /// <summary>15 for a current role or one that ended within a year, then 10 (≤ 3 years), 5 (≤ 6 years), else 0.</summary>
    public static int Recency(CvProfile profile, DateTimeOffset now)
    {
        if (profile.Experience.Any(e => e.IsCurrent)) return 15;
        var last = profile.Experience.Select(e => YearMonth(e.End) ?? YearMonth(e.Start)).Where(d => d is not null).Max();
        if (last is not { } date) return 0;
        var months = (now.Year - date.Year) * 12 + now.Month - date.Month;
        return months switch { <= 12 => 15, <= 36 => 10, <= 72 => 5, _ => 0 };
    }

    /// <summary>"2021-04" or "2021" (taken as December, the latest it can mean).</summary>
    public static (int Year, int Month)? YearMonth(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (!int.TryParse(value.AsSpan(0, Math.Min(4, value.Length)), NumberStyles.None, CultureInfo.InvariantCulture, out var year) || year is < 1900 or > 2100)
            return null;
        if (value.Length == 7 && int.TryParse(value.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month) && month is >= 1 and <= 12)
            return (year, month);
        return (year, 12);
    }
}
