using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalentReservoir.Domain.Jobs;

namespace TalentReservoir.Domain.Scoring;

public static class CriterionStatus
{
    public const string Met = "met";
    public const string Partial = "partial";
    public const string Unmet = "unmet";
    public const string Unknown = "unknown";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Met, Partial, Unmet, Unknown };

    public static decimal Credit(string status) => status switch { Met => 1m, Partial => 0.5m, _ => 0m };
}

public static class CriterionSource
{
    public const string Rules = "Rules";
    public const string Llm = "Llm";
    public const string Manual = "Manual";
}

/// <summary>One criterion's result in <c>fit_breakdown</c> (doc 04 §6.4).</summary>
public sealed record CriterionResult
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Importance { get; init; }
    public int Weight { get; init; }
    public required string Status { get; init; }
    public string? Evidence { get; init; }
    public required string Source { get; init; }

    /// <summary>Hash of the criterion's definition: an LLM or manual result is reused only for the same definition.</summary>
    public string? DefinitionHash { get; init; }
    public string? Note { get; init; }
    public Guid? By { get; init; }

    /// <summary>For an LLM result: the model that gave it (rule 5).</summary>
    public string? Model { get; init; }
}

/// <summary>Everything a score was computed from, stored on the application, so it can be recomputed exactly.</summary>
public sealed class FitBreakdown
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public int RubricVersion { get; set; }
    public Guid DocumentId { get; set; }
    public List<CriterionResult> Criteria { get; set; } = [];
    public List<string> Knockout { get; set; } = [];
    public int? Score { get; set; }
    public int? Rating { get; set; }
    public bool KnockoutFailed { get; set; }

    /// <summary>Done, NotNeeded, NoProvider or Failed.</summary>
    public string LlmStatus { get; set; } = "NotNeeded";
    public string? Model { get; set; }
    public string? PromptVersion { get; set; }
    public string? SchemaVersion { get; set; }
    public string? SchemaHash { get; set; }
    public string? Summary { get; set; }
    public List<string> Strengths { get; set; } = [];
    public List<string> Gaps { get; set; } = [];
    public List<string> InterviewQuestions { get; set; } = [];

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static FitBreakdown? FromJson(string? json) => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<FitBreakdown>(json, Json);

    /// <summary>Score, rating and knockout from the stored criteria alone.</summary>
    public void Recompute()
    {
        (Score, Rating, KnockoutFailed) = FitScore.Compute(Criteria, Knockout);
    }
}

/// <summary>The final score (doc 04 §6.3): weighted credit, knockout cap at 40, star bands.</summary>
public static class FitScore
{
    public const int KnockoutCap = 40;

    public static (int? Score, int? Rating, bool KnockoutFailed) Compute(IReadOnlyList<CriterionResult> criteria, IReadOnlyList<string> knockout)
    {
        var weights = criteria.Sum(c => c.Weight);
        if (weights == 0) return (null, null, false);
        var credit = criteria.Sum(c => c.Weight * CriterionStatus.Credit(c.Status));
        var score = (int)decimal.Round(100m * credit / weights, 0, MidpointRounding.AwayFromZero);
        var failed = criteria.Any(c => knockout.Contains(c.Id) && c.Status == CriterionStatus.Unmet);
        if (failed) score = Math.Min(score, KnockoutCap);
        return (score, Rating(score), failed);
    }

    public static int Rating(int score) => score switch { < 40 => 1, < 55 => 2, < 70 => 3, < 85 => 4, _ => 5 };

    public static string DefinitionHash(RubricCriterion c)
    {
        var text = string.Join('|', c.Kind, c.Value, c.Min?.ToString(CultureInfo.InvariantCulture), c.MinLevel,
            c.Fields is null ? null : string.Join(',', c.Fields), c.Text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
    }
}
