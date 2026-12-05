using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Search;

public sealed record SearchFilters
{
    public List<string>? Skills { get; init; }
    /// <summary>"all" (default) or "any".</summary>
    public string? SkillsMode { get; init; }
    public int? EducationMinRank { get; init; }
    public List<string>? DegreeFields { get; init; }
    public double? YearsMin { get; init; }
    public double? YearsMax { get; init; }
    public List<string>? Languages { get; init; }
    public List<string>? Certifications { get; init; }
    public List<string>? Titles { get; init; }
    public List<string>? Cities { get; init; }
    public List<Guid>? JobIds { get; init; }
    public List<string>? Status { get; init; }
    public DateOnly? ReceivedFrom { get; init; }
    public DateOnly? ReceivedTo { get; init; }
    public int? MinFitScore { get; init; }
    public int? MinQualityScore { get; init; }
    public List<string>? Tags { get; init; }
    public bool? HasFile { get; init; }
}

/// <summary>doc 05 §7. <c>semanticRatio</c> belongs to Phase 7b and is not accepted yet.</summary>
public sealed record SearchRequest
{
    public string? Q { get; init; }
    public SearchFilters? Filters { get; init; }
    public string? Sort { get; init; }
    public List<string>? Facets { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}

/// <summary>A piece of highlighted text: plain text, with <c>Match</c> set on the matched words. Never HTML.</summary>
public sealed record TextSegment(string Text, bool Match);

public sealed record SearchJob(Guid Id, string Label);

public sealed record SearchHit(
    Guid Id, string Code, string? FullName, string? Headline, string? CurrentTitle, List<string> Skills, double? YearsExperience,
    string? EducationLevel, string? LocationCity, List<string> Languages, int? BestFitScore, int? GeneralQualityScore, int TimesReceived,
    DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, string Status, List<string> Tags, bool HasFile, List<SearchJob> Jobs,
    Dictionary<string, List<TextSegment>> Highlights);

public sealed record SearchResult(List<SearchHit> Hits, int Total, int Page, int PageSize, int TotalPages,
    Dictionary<string, Dictionary<string, int>> Facets, int ProcessingTimeMs);

/// <summary>Who is searching: Admins and Recruiters see the whole reservoir, HiringManagers only applicants to their jobs.</summary>
public sealed record SearchViewer(Guid UserId, bool SeesAll);

/// <summary>
/// The reservoir search (doc 05 §2/§7). Every query is filtered by the tenant's org on the server, plus, for a
/// HiringManager, by the jobs assigned to them; the browser never reaches Meili. Query text is never logged.
/// </summary>
public sealed partial class CandidateSearch(MeiliClient meili, AppDbContext db, ITenantContext tenant, ILogger<CandidateSearch> logger)
{
    public const int MaxPageSize = 100;
    public const int MaxQueryLength = 200;
    public const int MaxListItems = 20;
    public const int MaxValueLength = 100;
    private const string Pre = "";
    private const string Post = "";

    public static readonly IReadOnlyDictionary<string, string> Facets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["skills"] = "skills", ["education_level"] = "education_level", ["languages"] = "languages", ["location_city"] = "location_city",
        ["titles_normalized"] = "titles_normalized", ["certifications"] = "certifications", ["degree_fields"] = "degree_fields",
        ["status"] = "status", ["tags"] = "tags",
    };

    public static readonly IReadOnlyDictionary<string, string?> Sorts = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["relevance"] = null, ["last_seen_at:desc"] = "last_seen_at:desc", ["first_seen_at:desc"] = "first_seen_at:desc",
        ["years_experience:desc"] = "years_experience:desc", ["best_fit_score:desc"] = "best_fit_score:desc",
        ["general_quality_score:desc"] = "general_quality_score:desc", ["times_received:desc"] = "times_received:desc",
    };

    public static readonly string[] StatusValues = ["Active", "DoNotContact", "Hired", "Blacklisted"];

    private static readonly string[] Highlighted = ["full_name", "current_title", "headline"];

    /// <param name="receivedSince">Only candidates received (last seen) at or after this: saved-search alerts (ADR 0020).</param>
    public async Task<SearchResult> SearchAsync(SearchViewer viewer, SearchRequest request, CancellationToken ct, DateTimeOffset? receivedSince = null)
    {
        List<Guid>? jobScope = null;
        if (!viewer.SeesAll)
        {
            jobScope = await db.UserJobAccess.AsNoTracking().Where(a => a.UserId == viewer.UserId).Select(a => a.JobId).ToListAsync(ct);
            if (jobScope.Count == 0) return new SearchResult([], 0, request.Page, request.PageSize, 0, [], 0);
            // Scores and job filters only within their own jobs (doc 06 §6, review M1/L1): best_fit_score spans every job, so
            // a HiringManager cannot filter or sort by it; asked-for jobs are intersected with theirs, never just ANDed.
            var filters = request.Filters ?? new SearchFilters();
            List<Guid>? jobIds = null;
            if (filters.JobIds is { Count: > 0 } asked)
            {
                jobIds = [.. asked.Where(jobScope.Contains)];
                if (jobIds.Count == 0) return new SearchResult([], 0, request.Page, request.PageSize, 0, [], 0);
            }
            request = request with
            {
                Filters = filters with { MinFitScore = null, JobIds = jobIds },
                Sort = request.Sort == "best_fit_score:desc" ? null : request.Sort,
            };
        }

        // A candidate code ("C-000123") is a lookup, not words: Meili would split it and match every code on "C".
        var q = request.Q?.Trim() ?? "";
        var filter = BuildFilter(tenant.OrgId, request.Filters, jobScope);
        if (receivedSince is { } since) filter += $" AND last_seen_at >= {Num(since.ToUnixTimeSeconds())}";
        if (CodePattern().IsMatch(q))
        {
            filter += $" AND code = {Quote(q.ToUpperInvariant())}";
            q = "";
        }
        var query = new JsonObject
        {
            ["q"] = q,
            ["filter"] = filter,
            ["page"] = request.Page,
            ["hitsPerPage"] = request.PageSize,
            ["attributesToHighlight"] = new JsonArray(Highlighted.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
            ["highlightPreTag"] = Pre,
            ["highlightPostTag"] = Post,
            ["attributesToRetrieve"] = new JsonArray(RetrievedFields.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
        };
        // A HiringManager gets no facets over other jobs' data: the facets are computed inside their scope anyway.
        var facets = (request.Facets ?? []).Where(Facets.ContainsKey).Distinct().Select(f => Facets[f]).ToList();
        if (facets.Count > 0) query["facets"] = new JsonArray(facets.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray());
        if (request.Sort is { } s && Sorts.TryGetValue(s, out var sort) && sort is not null) query["sort"] = new JsonArray(sort);

        var answer = await meili.SearchAsync(SearchSchema.Index, query, ct);
        var hits = answer.GetProperty("hits").EnumerateArray().Select(h => Hit(h, jobScope)).ToList();
        var facetResult = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        if (answer.TryGetProperty("facetDistribution", out var distribution) && distribution.ValueKind == JsonValueKind.Object)
            foreach (var facet in distribution.EnumerateObject())
                facetResult[facet.Name] = facet.Value.EnumerateObject().ToDictionary(v => v.Name, v => v.Value.GetInt32(), StringComparer.Ordinal);
        var total = answer.TryGetProperty("totalHits", out var t) ? t.GetInt32() : hits.Count;
        var pages = answer.TryGetProperty("totalPages", out var p) ? p.GetInt32() : 1;
        var ms = answer.TryGetProperty("processingTimeMs", out var pt) ? pt.GetInt32() : 0;
        Log.Searched(logger, hits.Count, total, ms); // aggregate only: never the query text (doc 05 §2)
        return new SearchResult(hits, total, request.Page, request.PageSize, pages, facetResult, ms);
    }

    private static readonly string[] RetrievedFields =
    [
        "id", "code", "full_name", "headline", "current_title", "skills", "years_experience", "education_level", "location_city", "languages",
        "best_fit_score", "general_quality_score", "times_received", "first_seen_at", "last_seen_at", "status", "tags", "has_file", "applied_jobs",
    ];

    /// <summary>
    /// The Meili filter: always the org, plus the HiringManager's jobs, plus the user's filters. Values are quoted and
    /// escaped; numbers are formatted invariantly; unknown statuses are dropped, so user input cannot change its structure.
    /// </summary>
    public static string BuildFilter(Guid orgId, SearchFilters? f, IReadOnlyCollection<Guid>? jobScope)
    {
        var parts = new List<string> { $"org_id = {Quote(orgId.ToString())}" };
        if (jobScope is not null) parts.Add($"applied_job_ids IN [{string.Join(", ", jobScope.Select(j => Quote(j.ToString())))}]");
        if (f is null) return string.Join(" AND ", parts);

        if (Values(f.Skills) is { Count: > 0 } skills)
            parts.Add(string.Equals(f.SkillsMode, "any", StringComparison.Ordinal) ? $"skills IN [{List(skills)}]" : string.Join(" AND ", skills.Select(s => $"skills = {Quote(s)}")));
        if (f.EducationMinRank is { } rank) parts.Add($"education_level_rank >= {Num(rank)}");
        AddAny(parts, "degree_fields", f.DegreeFields);
        if (f.YearsMin is { } min) parts.Add($"years_experience >= {Num(min)}");
        if (f.YearsMax is { } max) parts.Add($"years_experience <= {Num(max)}");
        if (Values(f.Languages) is { Count: > 0 } languages) parts.Add(string.Join(" AND ", languages.Select(l => $"languages = {Quote(l)}")));
        AddAny(parts, "certifications", f.Certifications);
        AddAny(parts, "titles_normalized", f.Titles);
        AddAny(parts, "location_city", f.Cities);
        if (f.JobIds is { Count: > 0 } jobs) parts.Add($"applied_job_ids IN [{string.Join(", ", jobs.Take(MaxListItems).Select(j => Quote(j.ToString())))}]");
        if (f.Status?.Where(StatusValues.Contains).ToList() is { Count: > 0 } status) parts.Add($"status IN [{List(status)}]");
        if (f.ReceivedFrom is { } from) parts.Add($"last_seen_at >= {Num(new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds())}");
        if (f.ReceivedTo is { } to) parts.Add($"last_seen_at < {Num(new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds())}");
        if (f.MinFitScore is { } fit) parts.Add($"best_fit_score >= {Num(fit)}");
        if (f.MinQualityScore is { } quality) parts.Add($"general_quality_score >= {Num(quality)}");
        if (Values(f.Tags) is { Count: > 0 } tags) parts.Add(string.Join(" AND ", tags.Select(t => $"tags = {Quote(t)}")));
        if (f.HasFile is { } hasFile) parts.Add($"has_file = {(hasFile ? "true" : "false")}");
        return string.Join(" AND ", parts.Select(p => p.Contains(" AND ", StringComparison.Ordinal) && !p.StartsWith('(') ? $"({p})" : p));
    }

    private static void AddAny(List<string> parts, string field, List<string>? values)
    {
        if (Values(values) is { Count: > 0 } v) parts.Add($"{field} IN [{List(v)}]");
    }

    private static List<string> Values(List<string>? values) =>
        values?.Select(v => v.Trim()).Where(v => v.Length is > 0 and <= MaxValueLength).Distinct(StringComparer.Ordinal).Take(MaxListItems).ToList() ?? [];

    private static string List(IEnumerable<string> values) => string.Join(", ", values.Select(Quote));

    /// <summary>A Meili filter string literal: backslash and double quote escaped, control characters removed.</summary>
    public static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            if (char.IsControl(c)) continue;
            if (c is '"' or '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    private static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static SearchHit Hit(JsonElement h, IReadOnlyCollection<Guid>? jobScope)
    {
        // Id and label travel together in one object, so they can never be paired wrongly (review L2).
        var jobs = (h.TryGetProperty("applied_jobs", out var applied) && applied.ValueKind == JsonValueKind.Array ? applied.EnumerateArray().ToList() : [])
            .Where(j => j.ValueKind == JsonValueKind.Object && Guid.TryParse(Str(j, "id"), out _))
            .Select(j => new SearchJob(Guid.Parse(Str(j, "id")!), Str(j, "label") ?? ""))
            .Where(j => jobScope is null || jobScope.Contains(j.Id)) // a HiringManager sees only their own jobs
            .ToList();
        var highlights = new Dictionary<string, List<TextSegment>>(StringComparer.Ordinal);
        if (h.TryGetProperty("_formatted", out var formatted))
            foreach (var field in Highlighted)
                if (formatted.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()!.Contains(Pre, StringComparison.Ordinal))
                    highlights[field] = Segments(value.GetString()!);
        return new SearchHit(
            Guid.Parse(h.GetProperty("id").GetString()!), h.GetProperty("code").GetString()!, Str(h, "full_name"), Str(h, "headline"),
            Str(h, "current_title"), Strings(h, "skills"), Dbl(h, "years_experience"), Str(h, "education_level"), Str(h, "location_city"),
            Strings(h, "languages"), jobScope is null ? Int(h, "best_fit_score") : null, Int(h, "general_quality_score"), Int(h, "times_received") ?? 0,
            DateTimeOffset.FromUnixTimeSeconds(Long(h, "first_seen_at")), DateTimeOffset.FromUnixTimeSeconds(Long(h, "last_seen_at")),
            Str(h, "status") ?? "Active", Strings(h, "tags"), h.TryGetProperty("has_file", out var f) && f.ValueKind == JsonValueKind.True, jobs, highlights);
    }

    /// <summary>Marker-delimited text → segments: [a], [b, match], [c]. Indexed text never contains the markers (they are
    /// stripped when documents are built), so only Meili's or Postgres' highlighting produces them.</summary>
    /// <summary>Removes the highlight markers from source text, so a CV cannot forge a highlight (review L3).</summary>
    public static string WithoutMarkers(string text) =>
        text.Contains('\uE000', StringComparison.Ordinal) || text.Contains('\uE001', StringComparison.Ordinal)
            ? text.Replace("\uE000", "", StringComparison.Ordinal).Replace("\uE001", "", StringComparison.Ordinal)
            : text;

    public static List<TextSegment> Segments(string formatted)
    {
        var result = new List<TextSegment>();
        var match = false;
        var sb = new StringBuilder();
        foreach (var c in formatted)
        {
            if (c is '' or '')
            {
                if (sb.Length > 0) result.Add(new TextSegment(sb.ToString(), match));
                sb.Clear();
                match = c == '';
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) result.Add(new TextSegment(sb.ToString(), match));
        return result;
    }

    private static string? Str(JsonElement h, string name) => h.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement h, string name) => h.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static double? Dbl(JsonElement h, string name) => h.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static long Long(JsonElement h, string name) => h.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static List<string> Strings(JsonElement h, string name) =>
        h.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];

    [System.Text.RegularExpressions.GeneratedRegex(@"^[Cc]-\d{6,9}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, 100)]
    private static partial System.Text.RegularExpressions.Regex CodePattern();

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Debug, Message = "Search: {Hits} hits of {Total} in {Ms} ms.")]
        public static partial void Searched(ILogger logger, int hits, int total, int ms);
    }
}
