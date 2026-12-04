using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace TalentReservoir.Infrastructure.Search;

/// <summary>The <c>candidates</c> index (doc 05 §3): one document per candidate, every org in one index, filtered by org_id.</summary>
public static class SearchSchema
{
    public const string Index = "candidates";
    public const string TempIndex = "candidates_tmp";
    public const int MaxTotalHits = 5000;
    public const int MaxSynonymKeys = 20_000;

    public static readonly string[] Searchable =
    [
        "full_name", "code", "current_title", "titles", "skills", "target_roles", "certifications", "degree_fields", "companies",
        "institutions", "headline", "summary_text",
    ];

    public static readonly string[] Filterable =
    [
        "id", "org_id", "code", "skills", "titles_normalized", "education_level", "education_level_rank", "degree_fields", "languages", "certifications",
        "years_experience", "location_city", "applied_job_ids", "best_fit_score", "general_quality_score", "times_received", "first_seen_at",
        "last_seen_at", "status", "tags", "has_file", "indexed_at",
    ];

    public static readonly string[] Sortable =
        ["last_seen_at", "first_seen_at", "years_experience", "best_fit_score", "general_quality_score", "times_received"];

    /// <summary>
    /// Curated title and abbreviation synonyms (doc 05 §3). Generic vocabulary only: nothing organization-specific (rule 15).
    /// Each group's terms are mutual synonyms.
    /// </summary>
    public static readonly string[][] CuratedGroups =
    [
        ["accountant", "accounting officer"],
        ["js", "javascript"],
        ["ts", "typescript"],
        ["hr", "human resources"],
        ["qa", "quality assurance"],
        ["qc", "quality control"],
        ["hse", "health and safety"],
        ["pm", "project manager"],
        ["it", "information technology"],
        ["ui", "user interface"],
        ["ux", "user experience"],
        ["ml", "machine learning"],
        ["ai", "artificial intelligence"],
        ["cs", "computer science"],
        ["ee", "electrical engineering"],
        ["mba", "master of business administration"],
        ["cpa", "certified public accountant"],
        ["acca", "association of chartered certified accountants"],
        ["ifrs", "international financial reporting standards"],
        ["erp", "enterprise resource planning"],
        ["crm", "customer relationship management"],
        ["k8s", "kubernetes"],
        ["dotnet", ".net", "c#"],
        ["postgres", "postgresql"],
        ["ms excel", "microsoft excel", "excel"],
        ["admin", "administrator"],
        ["sysadmin", "system administrator"],
        ["devops", "site reliability engineer", "sre"],
        ["receptionist", "front desk"],
        ["driver", "chauffeur"],
    ];

    /// <summary>Settings for the index; the synonyms combine the curated list and the skills catalogue.</summary>
    public static JsonObject Settings(IReadOnlyDictionary<string, string[]> synonyms) => new()
    {
        ["searchableAttributes"] = Array(Searchable),
        ["filterableAttributes"] = Array(Filterable),
        ["sortableAttributes"] = Array(Sortable),
        ["displayedAttributes"] = Array(["*"]),
        ["rankingRules"] = Array(["words", "typo", "proximity", "attribute", "sort", "exactness", "general_quality_score:desc"]),
        ["synonyms"] = new JsonObject(synonyms.OrderBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => KeyValuePair.Create(s.Key, (JsonNode?)Array(s.Value)))),
        ["typoTolerance"] = new JsonObject
        {
            ["enabled"] = true,
            ["disableOnAttributes"] = Array(["code"]),
            ["minWordSizeForTypos"] = new JsonObject { ["oneTypo"] = 4, ["twoTypos"] = 8 },
        },
        ["faceting"] = new JsonObject { ["maxValuesPerFacet"] = 200 },
        ["pagination"] = new JsonObject { ["maxTotalHits"] = MaxTotalHits },
        ["proximityPrecision"] = "byAttribute",
    };

    /// <summary>Groups of mutual synonyms → Meili's one-way map, lowercased, each term pointing at the others.</summary>
    public static Dictionary<string, string[]> SynonymMap(IEnumerable<IReadOnlyCollection<string>> groups)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var terms = group.Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length is > 0 and <= 100).Distinct(StringComparer.Ordinal).ToList();
            if (terms.Count < 2) continue;
            foreach (var term in terms)
            {
                if (!map.TryGetValue(term, out var set))
                {
                    if (map.Count >= MaxSynonymKeys) break;
                    map[term] = set = new HashSet<string>(StringComparer.Ordinal);
                }
                foreach (var other in terms) if (other != term && set.Count < 20) set.Add(other);
            }
        }
        return map.ToDictionary(p => p.Key, p => p.Value.Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
    }

    public static string Hash(JsonObject settings) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.ToJsonString())))[..16].ToLowerInvariant();

    private static JsonArray Array(IEnumerable<string> values) => new(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
}
