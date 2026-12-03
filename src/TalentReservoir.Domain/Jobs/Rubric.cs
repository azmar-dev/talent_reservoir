using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TalentReservoir.Domain.Scoring;

namespace TalentReservoir.Domain.Jobs;

/// <summary>
/// What a job asks for, used to score applications (doc 04 §6). Stored as JSON on the job in snake_case,
/// exactly the shape documented in doc 04; the API exchanges the same object in camelCase.
/// </summary>
public sealed partial class Rubric
{
    public const int MaxCriteria = 40;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static Rubric Empty => new();

    /// <summary>Set by the server on save (1 for a new job, +1 per change); a client value is ignored.</summary>
    public int Version { get; set; } = 1;
    public List<RubricCriterion> Criteria { get; init; } = [];

    /// <summary>Ids of "must" criteria whose failure caps the fit score at 40 (doc 04 §6).</summary>
    public List<string> Knockout { get; init; } = [];

    public static Rubric FromJson(string? json) =>
        string.IsNullOrWhiteSpace(json) ? Empty : JsonSerializer.Deserialize<Rubric>(json, Json) ?? Empty;

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Validation errors keyed by field path (e.g. <c>criteria[2].value</c>); empty when valid.</summary>
    public IReadOnlyDictionary<string, string> Validate()
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var criteria = Criteria ?? [];
        var knockout = Knockout ?? [];
        if (criteria.Count > MaxCriteria) errors["criteria"] = $"At most {MaxCriteria} criteria.";

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < criteria.Count && i < MaxCriteria; i++)
        {
            var c = criteria[i];
            var at = string.Create(CultureInfo.InvariantCulture, $"criteria[{i}]");
            if (c is null) { errors[at] = "Missing criterion."; continue; }
            if (c.Id is null || !CriterionId().IsMatch(c.Id)) errors[$"{at}.id"] = "Use 1–16 letters, digits, '-' or '_'.";
            else if (!ids.Add(c.Id)) errors[$"{at}.id"] = "Each criterion needs its own id.";
            else if (ProtectedAttributes.FindTermInId(c.Id) is { } term) errors[$"{at}.id"] = $"Ids cannot refer to protected personal attributes (\"{term}\").";
            if (c.Importance is not (RubricImportance.Must or RubricImportance.Nice)) errors[$"{at}.importance"] = "Choose must or nice.";
            if (c.Weight is < 1 or > 5) errors[$"{at}.weight"] = "Weight is 1–5.";
            c.ValidateKind(at, errors);
        }

        var must = criteria.Where(c => c?.Importance == RubricImportance.Must).Select(c => c!.Id).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in knockout)
        {
            string? problem = k is null || !ids.Contains(k) ? "Unknown criterion."
                : !seen.Add(k) ? "A criterion is listed twice."
                : !must.Contains(k) ? $"Only 'must' criteria can be knockouts ('{k}')."
                : null;
            if (problem is null) continue;
            errors["knockout"] = problem;
            break;
        }
        return errors;
    }

    /// <summary>
    /// A copy with text trimmed and only the fields each criterion's kind uses, so stored rubrics are clean
    /// and compare equal after a round trip. Call after <see cref="Validate"/> succeeded.
    /// </summary>
    public Rubric Normalized() => new()
    {
        Version = Version,
        Criteria = (Criteria ?? []).Select(c => new RubricCriterion
        {
            Id = c.Id,
            Kind = c.Kind,
            Importance = c.Importance,
            Weight = c.Weight,
            Value = c.Kind is RubricKind.Skill or RubricKind.Certification or RubricKind.Language ? c.Value?.Trim() : null,
            Min = c.Kind == RubricKind.YearsExperience ? c.Min : null,
            MinLevel = c.Kind is RubricKind.Education or RubricKind.Language ? c.MinLevel : null,
            Fields = c.Kind == RubricKind.Education && c.Fields is { Count: > 0 } f ? f.Select(x => x.Trim()).ToList() : null,
            Text = c.Kind == RubricKind.Custom ? c.Text?.Trim() : null,
        }).ToList(),
        Knockout = [.. Knockout ?? []],
    };

    [GeneratedRegex("^[A-Za-z0-9_-]{1,16}$", RegexOptions.CultureInvariant)]
    private static partial Regex CriterionId();
}

/// <summary>
/// One rubric line. Which fields apply depends on <see cref="Kind"/>:
/// skill and certification use <see cref="Value"/>; years_experience uses <see cref="Min"/>; education uses
/// <see cref="MinLevel"/> and optional <see cref="Fields"/>; language uses <see cref="Value"/> and <see cref="MinLevel"/>;
/// custom uses <see cref="Text"/>.
/// </summary>
public sealed class RubricCriterion
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public string? Value { get; init; }
    public decimal? Min { get; init; }
    public string? MinLevel { get; init; }
    public List<string>? Fields { get; init; }
    public string? Text { get; init; }
    public required string Importance { get; init; }
    public int Weight { get; init; } = 1;

    internal void ValidateKind(string at, Dictionary<string, string> errors)
    {
        switch (Kind)
        {
            case RubricKind.Skill or RubricKind.Certification:
                Phrase(errors, $"{at}.value", Value, 100);
                break;
            case RubricKind.YearsExperience:
                if (Min is not { } years || years < 0 || years > 50 || decimal.Round(years, 1) != years)
                    errors[$"{at}.min"] = "Years must be 0–50 (one decimal at most).";
                break;
            case RubricKind.Education:
                if (MinLevel is null || !RubricLevels.Education.Contains(MinLevel, StringComparer.Ordinal))
                    errors[$"{at}.minLevel"] = "Choose an education level.";
                if (Fields is { } fields)
                {
                    if (fields.Count > 10) errors[$"{at}.fields"] = "At most 10 fields of study.";
                    for (var i = 0; i < fields.Count && i < 10; i++)
                        Phrase(errors, string.Create(CultureInfo.InvariantCulture, $"{at}.fields[{i}]"), fields[i], 100);
                }
                break;
            case RubricKind.Language:
                Phrase(errors, $"{at}.value", Value, 60);
                if (MinLevel is null || !RubricLevels.Language.Contains(MinLevel, StringComparer.Ordinal))
                    errors[$"{at}.minLevel"] = "Choose a proficiency level.";
                break;
            case RubricKind.Custom:
                Phrase(errors, $"{at}.text", Text, 300);
                break;
            default:
                errors[$"{at}.kind"] = "Unknown criterion type.";
                break;
        }
    }

    private static void Phrase(Dictionary<string, string> errors, string field, string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) errors[field] = "Required.";
        else if (value.Length > max) errors[field] = $"At most {max} characters.";
        else if (value.Any(char.IsControl)) errors[field] = "Remove line breaks and control characters.";
        // CLAUDE.md rule 4: protected attributes never feed scoring.
        else if (ProtectedAttributes.FindTerm(value) is { } term)
            errors[field] = $"Criteria cannot refer to protected personal attributes (\"{term}\"). Describe the skill or experience instead.";
    }
}

public static class RubricKind
{
    public const string Skill = "skill";
    public const string YearsExperience = "years_experience";
    public const string Education = "education";
    public const string Language = "language";
    public const string Certification = "certification";
    public const string Custom = "custom";

    public static readonly IReadOnlyList<string> All = [Skill, YearsExperience, Education, Language, Certification, Custom];
}

public static class RubricImportance
{
    public const string Must = "must";
    public const string Nice = "nice";
}

/// <summary>Ordered lowest to highest; the same values the CV extraction schema uses.</summary>
public static class RubricLevels
{
    public static readonly IReadOnlyList<string> Education = ["HighSchool", "Diploma", "Bachelor", "Master", "PhD"];
    public static readonly IReadOnlyList<string> Language = ["Basic", "Intermediate", "Professional", "Fluent", "Native"];
}
