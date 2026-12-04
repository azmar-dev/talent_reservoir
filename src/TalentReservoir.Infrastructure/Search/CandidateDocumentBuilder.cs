using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Search;

/// <summary>
/// Builds <c>candidates</c> index documents from Postgres (doc 05 §3) for the current tenant. Postgres is the source of
/// truth (rule 11): the document always reflects the candidate's state now, so building twice gives the same result.
/// </summary>
public sealed class CandidateDocumentBuilder(AppDbContext db, ITenantContext tenant)
{
    public const int SummaryChars = 1500;
    public const int TextPrefixChars = 6000; // read from the DB before redaction; enough for 1,500 clean characters

    /// <summary>Documents for the given ids; <c>Missing</c> are ids with no live candidate (merged or erased): delete them.</summary>
    public async Task<(List<JsonObject> Documents, List<Guid> Missing)> BuildAsync(IReadOnlyCollection<Guid> ids, long indexedAt, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        var candidates = await db.Candidates.AsNoTracking().Where(c => list.Contains(c.Id) && c.MergedIntoId == null).ToListAsync(ct);
        var found = candidates.Select(c => c.Id).ToList();
        var missing = list.Except(found).ToList();
        if (found.Count == 0) return ([], missing);

        var skills = await (from cs in db.CandidateSkills.AsNoTracking()
                            join s in db.Skills.AsNoTracking() on cs.SkillId equals s.Id
                            join canon in db.Skills.AsNoTracking() on s.CanonicalId equals canon.Id into cg
                            from canon in cg.DefaultIfEmpty()
                            where found.Contains(cs.CandidateId)
                            select new { cs.CandidateId, Name = canon != null ? canon.Name : s.Name }).ToListAsync(ct);
        var experience = await db.CandidateExperience.AsNoTracking().Where(e => found.Contains(e.CandidateId)).OrderBy(e => e.Ordinal)
            .Select(e => new { e.CandidateId, e.Title, e.TitleNormalized, e.Company, e.IsCurrent }).ToListAsync(ct);
        var education = await db.CandidateEducation.AsNoTracking().Where(e => found.Contains(e.CandidateId))
            .Select(e => new { e.CandidateId, e.Field, e.Institution }).ToListAsync(ct);
        var languages = await db.CandidateLanguages.AsNoTracking().Where(l => found.Contains(l.CandidateId))
            .Select(l => new { l.CandidateId, l.Language }).ToListAsync(ct);
        var certifications = await db.CandidateCertifications.AsNoTracking().Where(c => found.Contains(c.CandidateId))
            .Select(c => new { c.CandidateId, c.Name }).ToListAsync(ct);
        var applications = await (from a in db.Applications.AsNoTracking()
                                  join j in db.Jobs.AsNoTracking() on a.JobId equals j.Id
                                  where found.Contains(a.CandidateId)
                                  select new { a.CandidateId, JobId = j.Id, j.Title, j.Code, a.FitScore }).ToListAsync(ct);
        var docIds = candidates.Where(c => c.PrimaryDocumentId != null).Select(c => c.PrimaryDocumentId!.Value).ToList();
        var texts = await db.CvDocuments.AsNoTracking().Where(d => docIds.Contains(d.Id))
            .Select(d => new { d.Id, Text = d.TextContent.Substring(0, TextPrefixChars), d.ExtractionJson }).ToListAsync(ct);
        var targetRoles = texts.ToDictionary(t => t.Id, t => t.ExtractionJson is null ? [] : Domain.Candidates.CvProfile.FromJson(t.ExtractionJson).TargetRoles);
        var region = OrgSettings.FromJson(await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct))
            .DefaultPhoneRegion;

        var documents = new List<JsonObject>(candidates.Count);
        foreach (var c in candidates)
        {
            var exp = experience.Where(e => e.CandidateId == c.Id).ToList();
            var apps = applications.Where(a => a.CandidateId == c.Id).ToList();
            var text = c.PrimaryDocumentId is { } d ? texts.FirstOrDefault(t => t.Id == d)?.Text : null;
            documents.Add(new JsonObject
            {
                ["id"] = c.Id.ToString(),
                ["org_id"] = c.OrgId.ToString(),
                ["code"] = c.Code,
                ["full_name"] = Clean(c.FullName),
                ["headline"] = Clean(c.Headline),
                ["current_title"] = Clean((exp.FirstOrDefault(e => e.IsCurrent) ?? exp.FirstOrDefault())?.Title),
                ["titles"] = Strings(exp.Select(e => e.Title)),
                ["titles_normalized"] = Strings(exp.Select(e => e.TitleNormalized)),
                ["target_roles"] = Strings(c.PrimaryDocumentId is { } p && targetRoles.TryGetValue(p, out var roles) ? roles : []),
                ["skills"] = Strings(skills.Where(s => s.CandidateId == c.Id).Select(s => s.Name)),
                ["companies"] = Strings(exp.Select(e => e.Company)),
                ["education_level"] = c.HighestEducationLevel?.ToString(),
                ["education_level_rank"] = c.HighestEducationLevel is { } level ? (int)level : null,
                ["degree_fields"] = Strings(education.Where(e => e.CandidateId == c.Id).Select(e => e.Field)),
                ["institutions"] = Strings(education.Where(e => e.CandidateId == c.Id).Select(e => e.Institution)),
                ["languages"] = Strings(languages.Where(l => l.CandidateId == c.Id).Select(l => l.Language)),
                ["certifications"] = Strings(certifications.Where(x => x.CandidateId == c.Id).Select(x => x.Name)),
                ["years_experience"] = c.YearsExperience is { } y ? (double)y : null,
                ["location_city"] = Clean(c.LocationCity),
                ["applied_job_ids"] = Strings(apps.Select(a => a.JobId.ToString())),
                ["applied_job_titles"] = Strings(apps.Select(a => $"{a.Title} ({a.Code})")),
                ["applied_jobs"] = new JsonArray(apps.DistinctBy(a => a.JobId).Take(100)
                    .Select(a => (JsonNode)new JsonObject { ["id"] = a.JobId.ToString(), ["label"] = Clean($"{a.Title} ({a.Code})") }).ToArray()),
                ["best_fit_score"] = apps.Max(a => (int?)a.FitScore),
                ["general_quality_score"] = c.GeneralQualityScore is { } q ? (int)q : null,
                ["times_received"] = c.TimesReceived,
                ["first_seen_at"] = c.FirstSeenAt.ToUnixTimeSeconds(),
                ["last_seen_at"] = c.LastSeenAt.ToUnixTimeSeconds(),
                ["status"] = c.Status.ToString(),
                ["tags"] = Strings(c.Tags),
                ["has_file"] = c.PrimaryDocumentId is not null,
                ["summary_text"] = text is null ? null : Summary(text, region),
                ["indexed_at"] = indexedAt,
            });
        }
        return (documents, missing);
    }

    /// <summary>The start of the CV text with contact details removed (doc 05 §3: never the full text, never contacts).</summary>
    public static string Summary(string text, string? region)
    {
        // The prefix may end mid-token (a phone number cut in two escapes the patterns): cut at the last whitespace (review L10).
        if (text.Length >= TextPrefixChars && text.LastIndexOfAny([' ', '\n', '\t', '\r']) is > 0 and var cut) text = text[..cut];
        var clean = CandidateSearch.WithoutMarkers(LlmInputBuilder.Redact(text, region));
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\s+", " ", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        return clean.Length <= SummaryChars ? clean : clean[..SummaryChars];
    }

    private static string? Clean(string? value) => value is null ? null : CandidateSearch.WithoutMarkers(value);

    private static JsonArray Strings(IEnumerable<string?> values) => new(values.OfType<string>().Select(v => CandidateSearch.WithoutMarkers(v).Trim()).Where(v => v.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
}
