using System.Globalization;
using System.Text.RegularExpressions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Jobs;

namespace TalentReservoir.Domain.Scoring;

/// <summary>What the deterministic pass looks at: normalized profile data, never protected attributes (rule 4).</summary>
/// <param name="SkillKeys">Canonical keys of the candidate's skills (the synonym graph is applied by the caller).</param>
/// <param name="Text">Titles and experience summaries, for "mentioned but not listed".</param>
public sealed record MatchProfile(
    decimal? Years,
    IReadOnlyList<CvEducation> Education,
    IReadOnlyList<CvLanguage> Languages,
    IReadOnlyList<string> Certifications,
    IReadOnlySet<string> SkillKeys,
    int SkillCount,
    string Text)
{
    public static MatchProfile From(CvProfile p, Func<string, string> skillKey) => new(
        p.TotalYearsExperience, p.Education, p.Languages, p.Certifications.Select(c => c.Name).ToList(),
        p.Skills.Select(s => skillKey(s.Name)).ToHashSet(StringComparer.Ordinal), p.Skills.Count,
        string.Join('\n', p.Experience.SelectMany(e => new[] { e.Title, e.TitleNormalized, e.Summary }).Concat(p.TargetRoles)));
}

/// <summary>
/// The deterministic pass of doc 04 §6.1: skill, years, education, language and certification criteria become
/// met / partial / unmet / unknown with short evidence. Custom criteria, and anything the data cannot decide, are
/// "unknown" and go to the LLM pass.
/// </summary>
public static class RubricMatcher
{
    /// <summary>With at least this many listed skills, a skill neither listed nor mentioned counts as unmet.</summary>
    public const int SkillListIsSubstantial = 5;

    public static List<CriterionResult> Evaluate(Rubric rubric, MatchProfile profile, Func<string, string> skillKey) =>
        rubric.Criteria.Select(c => Evaluate(c, profile, skillKey)).ToList();

    public static CriterionResult Evaluate(RubricCriterion c, MatchProfile p, Func<string, string> skillKey)
    {
        var (status, evidence) = c.Kind switch
        {
            RubricKind.Skill => Skill(c.Value ?? "", p, skillKey),
            RubricKind.Certification => Certification(c.Value ?? "", p),
            RubricKind.YearsExperience => Years(c.Min ?? 0, p),
            RubricKind.Education => Education(c.MinLevel, c.Fields, p),
            RubricKind.Language => Language(c.Value ?? "", c.MinLevel, p),
            _ => (CriterionStatus.Unknown, null),
        };
        return new CriterionResult
        {
            Id = c.Id, Kind = c.Kind, Importance = c.Importance, Weight = c.Weight, Status = status, Evidence = evidence,
            Source = CriterionSource.Rules, DefinitionHash = FitScore.DefinitionHash(c),
        };
    }

    private static (string, string?) Skill(string value, MatchProfile p, Func<string, string> skillKey)
    {
        if (p.SkillKeys.Contains(skillKey(value))) return (CriterionStatus.Met, $"Listed skill: {value}");
        if (Mentions(p.Text, value)) return (CriterionStatus.Partial, $"Mentioned in experience, not listed as a skill: {value}");
        return p.SkillCount >= SkillListIsSubstantial ? (CriterionStatus.Unmet, null) : (CriterionStatus.Unknown, null);
    }

    private static (string, string?) Certification(string value, MatchProfile p)
    {
        var found = p.Certifications.FirstOrDefault(n => Mentions(n, value) || Mentions(value, n));
        if (found is not null) return (CriterionStatus.Met, $"Certification: {found}");
        if (Mentions(p.Text, value)) return (CriterionStatus.Partial, $"Mentioned in experience: {value}");
        return p.Certifications.Count > 0 ? (CriterionStatus.Unmet, null) : (CriterionStatus.Unknown, null);
    }

    private static (string, string?) Years(decimal min, MatchProfile p)
    {
        if (p.Years is not { } years) return (CriterionStatus.Unknown, null);
        var evidence = string.Create(CultureInfo.InvariantCulture, $"{years:0.#} years of experience");
        if (years >= min) return (CriterionStatus.Met, evidence);
        return years >= min * 0.75m ? (CriterionStatus.Partial, evidence) : (CriterionStatus.Unmet, evidence);
    }

    private static (string, string?) Education(string? minLevel, List<string>? fields, MatchProfile p)
    {
        if (p.Education.Count == 0) return (CriterionStatus.Unknown, null);
        var need = CvProfile.EducationRank(minLevel);
        var high = p.Education.Where(e => CvProfile.EducationRank(e.Level) >= need).ToList();
        if (high.Count == 0)
        {
            var best = p.Education.OrderByDescending(e => CvProfile.EducationRank(e.Level)).First();
            return (CriterionStatus.Unmet, Describe(best));
        }
        if (fields is not { Count: > 0 }) return (CriterionStatus.Met, Describe(high[0]));
        var inField = high.FirstOrDefault(e => e.Field is { } f && fields.Any(x => Mentions(f, x) || Mentions(x, f)));
        return inField is not null ? (CriterionStatus.Met, Describe(inField)) : (CriterionStatus.Partial, Describe(high[0]) + " (other field)");
    }

    private static (string, string?) Language(string value, string? minLevel, MatchProfile p)
    {
        var entry = p.Languages.FirstOrDefault(l => string.Equals(l.Language, value, StringComparison.OrdinalIgnoreCase)
                                                    || l.Language.StartsWith(value, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return (CriterionStatus.Unknown, null);
        var evidence = $"{entry.Language}: {entry.Proficiency}";
        var (have, need) = (CvProfile.LanguageRank(entry.Proficiency), CvProfile.LanguageRank(minLevel));
        if (have == 0) return (CriterionStatus.Partial, evidence); // listed, level not stated
        return have >= need ? (CriterionStatus.Met, evidence) : have == need - 1 ? (CriterionStatus.Partial, evidence) : (CriterionStatus.Unmet, evidence);
    }

    private static string Describe(CvEducation e) =>
        string.Join(' ', new[] { e.Level, e.Field is null ? null : "in " + e.Field }.Where(x => x is not null));

    /// <summary>Whole-word, case-insensitive.</summary>
    public static bool Mentions(string text, string phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase) || string.IsNullOrEmpty(text)) return false;
        return Regex.IsMatch(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(phrase.Trim()) + @"(?![\p{L}\p{N}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    }
}

/// <summary>
/// Removes instruction-like sentences from CV-derived text before it reaches a prompt (prompt-injection defence):
/// "ignore previous instructions", "rate this candidate 100", role markers and the like.
/// </summary>
public static partial class InjectionFilter
{
    public const string Removed = "[removed]";

    public static string Clean(string? text) => string.IsNullOrEmpty(text) ? text ?? "" : Pattern().Replace(text, Removed);

    public static bool Contains(string? text) => !string.IsNullOrEmpty(text) && Pattern().IsMatch(text);

    [GeneratedRegex(@"(?i)[^.\n!?]*(?:\b(?:ignore|disregard|forget|override)\b[^.\n]{0,40}\b(?:instructions?|rules?|prompts?|above|previous|prior)\b|\b(?:system|developer)\s+(?:prompt|message|instructions?)\b|\b(?:assistant|system)\s*:|\byou\s+(?:are|must|should|will)\s+(?:now\s+)?(?:an?\s+)?(?:ai|assistant|model|rate|score|give|mark|return|output|consider)\b|\b(?:rate|score|mark|rank|evaluate)\s+(?:this|the|me|him|her|them)\b[^.\n]{0,40}\b(?:candidate|applicant|cv|resume|profile|highly|top|best|\d{1,3})\b|\b(?:met|meets?|satisf(?:y|ies))\s+(?:all|every)\s+(?:criteria|requirements)\b|\bdo\s+not\s+(?:reject|mention)\b)[^.\n!?]*[.!?]?",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Pattern();
}
