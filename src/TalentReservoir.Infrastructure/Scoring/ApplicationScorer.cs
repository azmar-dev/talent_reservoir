using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Scoring;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Scoring;

/// <summary>Canonical skill keys for matching: the synonym graph applied to rubric and profile skill names.</summary>
public sealed class SkillKeys(AppDbContext db)
{
    public async Task<Func<string, string>> ForAsync(IEnumerable<string> names, CancellationToken ct)
    {
        var lowered = names.Select(SkillCatalog.Clean).OfType<string>().Select(n => n.ToLowerInvariant()).Distinct().ToList();
        var rows = await db.Skills.AsNoTracking().Where(s => lowered.Contains(s.Name)) // citext: case-insensitive
            .Select(s => new { s.Name, Key = s.CanonicalId ?? s.Id }).ToListAsync(ct);
        var map = rows.GroupBy(r => r.Name.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Key.ToString());
        return name => SkillCatalog.Clean(name)?.ToLowerInvariant() is { } n ? map.GetValueOrDefault(n, n) : "";
    }
}

/// <summary>
/// Scores an application against its job's rubric (doc 04 §6): the deterministic pass, then the LLM for custom and
/// unknown criteria. Manual overrides and earlier LLM results for an unchanged criterion are kept, so re-scoring
/// calls the LLM only for what changed. The whole breakdown is stored, so the score can be recomputed from it.
/// AI output is advisory (rule 5): nothing here rejects a candidate.
/// </summary>
public sealed partial class ApplicationScorer(
    AppDbContext db, ITenantContext tenant, SkillKeys skillKeys, ILlmProviderRouter router, LlmGateway gateway, CandidateRecords records, IClock clock)
{
    public const string ScoringVersion = "scoring.v1";
    public const string ScoringSchema = "fit_assessment.v1";

    /// <summary>A criterion's evidence counts only when this share of its words (3+ letters) occur in the profile.</summary>
    public const double MinEvidenceOverlap = 0.6;

    public async Task<bool> ScoreAsync(Guid applicationId, bool backlog, CancellationToken ct)
    {
        var application = await db.Applications.SingleOrDefaultAsync(a => a.Id == applicationId, ct);
        if (application?.JobId is not { } jobId) return false;
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, ct);
        var document = await db.CvDocuments.AsNoTracking().SingleAsync(d => d.Id == application.DocumentId, ct);
        if (document.ExtractionStatus != ExtractionStatus.Done || document.ExtractionJson is null) return false; // scored after extraction

        var rubric = Rubric.FromJson(job.RubricJson);
        if (rubric.Criteria.Count == 0) return false; // nothing to score against yet
        var previous = FitBreakdown.FromJson(application.FitBreakdownJson);
        if (previous is not null && previous.RubricVersion == job.RubricVersion && previous.DocumentId == document.Id && previous.LlmStatus != "NoProvider")
            return false; // already scored for this rubric and CV (rule 10)

        var profile = CvProfile.FromJson(document.ExtractionJson);
        var candidateName = await db.Candidates.AsNoTracking().Where(c => c.Id == application.CandidateId).Select(c => c.FullName).SingleOrDefaultAsync(ct);
        var breakdown = await AssessAsync(rubric, job, profile, document.Id, previous, backlog, ct, [profile.FullName, candidateName]);

        // The LLM call can take a while: a person's override made meanwhile wins (rule 5). The row version makes a
        // concurrent override fail this save, and the job runs again.
        await db.Entry(application).ReloadAsync(ct);
        if (FitBreakdown.FromJson(application.FitBreakdownJson) is { } latest && latest.DocumentId == document.Id)
        {
            for (var i = 0; i < breakdown.Criteria.Count; i++)
            {
                var c = breakdown.Criteria[i];
                if (latest.Criteria.FirstOrDefault(m => m.Id == c.Id && m.Source == CriterionSource.Manual && m.DefinitionHash == c.DefinitionHash) is { } manual)
                    breakdown.Criteria[i] = manual with { Weight = c.Weight, Importance = c.Importance };
            }
            breakdown.Recompute();
        }
        Store(application, breakdown, clock.UtcNow);
        records.Outbox(application.CandidateId, SearchOp.Upsert);
        await db.SaveChangesAsync(ct); // score and search outbox together (rule 11)
        return true;
    }

    /// <param name="names">The person's names: replaced in everything a TrainingAllowed provider receives (doc 04 §3.3).</param>
    public async Task<FitBreakdown> AssessAsync(Rubric rubric, Job job, CvProfile profile, Guid documentId, FitBreakdown? previous, bool backlog,
        CancellationToken ct, IReadOnlyList<string?>? names = null)
    {
        names = [.. names ?? [], profile.FullName];
        var keys = await skillKeys.ForAsync(profile.Skills.Select(s => s.Name).Concat(rubric.Criteria.Where(c => c.Kind == RubricKind.Skill).Select(c => c.Value ?? "")), ct);
        var clean = ForScoring(profile);
        var results = RubricMatcher.Evaluate(rubric, MatchProfile.From(clean, keys), keys);
        var breakdown = new FitBreakdown { RubricVersion = rubric.Version, DocumentId = documentId, Knockout = [.. rubric.Knockout] };

        // Keep what a person decided, and LLM answers for an unchanged criterion on the same CV.
        var sameDocument = previous?.DocumentId == documentId;
        for (var i = 0; i < results.Count; i++)
        {
            var old = previous?.Criteria.FirstOrDefault(p => p.Id == results[i].Id && p.DefinitionHash == results[i].DefinitionHash);
            if (old is null) continue;
            if (old.Source == CriterionSource.Manual && sameDocument) results[i] = old with { Weight = results[i].Weight, Importance = results[i].Importance };
            else if (old.Source == CriterionSource.Llm && sameDocument && results[i].Status == CriterionStatus.Unknown)
                results[i] = old with { Weight = results[i].Weight, Importance = results[i].Importance };
        }
        var open = results.Where(r => r.Source == CriterionSource.Rules && r.Status == CriterionStatus.Unknown).Select(r => r.Id).ToHashSet();
        if (previous is not null && sameDocument)
        {
            breakdown.Summary = previous.Summary;
            breakdown.Strengths = previous.Strengths;
            breakdown.Gaps = previous.Gaps;
            breakdown.InterviewQuestions = previous.InterviewQuestions;
            breakdown.Model = previous.Model;
            breakdown.PromptVersion = previous.PromptVersion;
        }

        if (open.Count > 0 || breakdown.Summary is null)
        {
            var provider = await router.ProviderForAsync(LlmPurpose.Scoring, ct);
            if (provider is null) breakdown.LlmStatus = open.Count > 0 ? "NoProvider" : breakdown.LlmStatus;
            else await LlmPassAsync(provider, rubric, job, clean, open, results, breakdown, backlog, names, ct);
        }
        breakdown.Criteria = results;
        breakdown.Recompute();
        return breakdown;
    }

    private async Task LlmPassAsync(ILlmProvider provider, Rubric rubric, Job job, CvProfile profile, HashSet<string> open,
        List<CriterionResult> results, FitBreakdown breakdown, bool backlog, IReadOnlyList<string?> names, CancellationToken ct)
    {
        var criteria = new JsonArray(rubric.Criteria.Where(c => open.Contains(c.Id)).Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id, ["kind"] = c.Kind, ["value"] = c.Value, ["min"] = c.Min, ["min_level"] = c.MinLevel,
            ["fields"] = c.Fields is null ? null : new JsonArray(c.Fields.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
            ["text"] = c.Text, ["importance"] = c.Importance,
        }).ToArray());
        // Contacts never (rule 3), as a safety net: the extraction had none. For a provider that may train on data also
        // the person's names, which a NoTraining extraction may have repeated in free text, and, if strict, current employers.
        profile = profile.Clone();
        var nameWords = string.Join(' ', names.OfType<string>());
        var training = provider.DataPolicy == LlmDataPolicy.TrainingAllowed;
        profile.MapStrings(s => training ? NameHeuristic.Redact(LlmInputBuilder.Redact(s, null), nameWords) : LlmInputBuilder.Redact(s, null));
        if (training)
        {
            var json = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
            if (OrgSettings.FromJson(json).AiStrictRedaction)
                foreach (var e in profile.Experience.Where(e => e.IsCurrent)) e.Company = null; // doc 04 §3.3
        }
        var profileJson = profile.ToJson();
        var template = PromptLibrary.Get(ScoringVersion);
        var (system, user) = PromptTemplate.Render(template, new Dictionary<string, string>
        {
            ["JOB_TITLE"] = job.Title,
            ["JOB_REQUIREMENTS"] = Cut(WithoutProtectedAttributes(job.RequirementsMd), 4000),
            ["CRITERIA_JSON"] = criteria.ToJsonString(),
            ["PROFILE_JSON"] = profileJson,
        });
        LlmAnswer answer;
        try
        {
            answer = await gateway.CompleteAsync(provider, new LlmJsonRequest(LlmPurpose.Scoring, ScoringSchema, ScoringVersion, system, user),
                backlog, PromptTemplate.Hash(template), ct);
        }
        catch (LlmAnswerRejectedException)
        {
            breakdown.LlmStatus = "Failed"; // the deterministic part stands
            return;
        }

        var evidenceText = Words(profile.FreeText()); // values only: JSON keys and enum names are not evidence
        foreach (var item in answer.Value["criteria"]?.AsArray() ?? [])
        {
            var id = item?["id"]?.GetValue<string>();
            var index = results.FindIndex(r => r.Id == id);
            if (index < 0 || !open.Remove(id!)) continue; // only criteria that were asked, once each
            var status = item!["status"]?.GetValue<string>() ?? CriterionStatus.Unknown;
            var evidence = item["evidence"] is JsonValue v && v.TryGetValue<string>(out var e) ? Cut(e, 200) : null;
            if (!CriterionStatus.All.Contains(status)) status = CriterionStatus.Unknown;
            // A verdict needs evidence that is really in the profile; otherwise it is unknown (doc 04 §6, injection defence).
            if (status != CriterionStatus.Unknown && (evidence is null || !Supported(evidence, evidenceText))) (status, evidence) = (CriterionStatus.Unknown, null);
            if (status == CriterionStatus.Unknown) evidence = null;
            results[index] = results[index] with { Status = status, Evidence = evidence, Source = CriterionSource.Llm, Model = Cut(answer.Model, 100) };
        }
        breakdown.Summary = SafeText(answer.Value["summary"]?.GetValue<string>(), 600);
        breakdown.Strengths = SafeList(answer.Value["strengths"], 120);
        breakdown.Gaps = SafeList(answer.Value["gaps"], 120);
        breakdown.InterviewQuestions = SafeList(answer.Value["interview_questions"], 200);
        breakdown.Model = Cut(answer.Model, 100);
        breakdown.PromptVersion = ScoringVersion;
        breakdown.SchemaVersion = ScoringSchema;
        breakdown.SchemaHash = answer.SchemaHash;
        breakdown.LlmStatus = "Done";
    }

    public static void Store(JobApplication application, FitBreakdown breakdown, DateTimeOffset now)
    {
        application.FitScore = (short?)breakdown.Score;
        application.FitRating = (short?)breakdown.Rating;
        application.KnockoutFailed = breakdown.KnockoutFailed;
        application.FitBreakdownJson = breakdown.ToJson();
        application.ScoredWithRubricVersion = breakdown.RubricVersion;
        application.ScoredModel = breakdown.Model is { } m ? Cut(m, 100) : null;
        application.ScoredPromptVersion = breakdown.PromptVersion ?? "rules";
        application.ScoredAt = now;
    }

    /// <summary>
    /// What scoring may see (rule 4): no name, location or CV language (proxies for nationality), no links; free text
    /// passed through the injection filter.
    /// </summary>
    public static CvProfile ForScoring(CvProfile p)
    {
        var copy = p.Clone();
        copy.FullName = null;
        copy.Location = null;
        copy.LanguageOfCv = null;
        copy.LinksPresent = [];
        copy.ExtractionWarnings = [];
        // Age proxies (graduation and certification years) and the institution (may reveal religion or ethnicity): no
        // criterion uses them (rule 4).
        foreach (var e in copy.Education) (e.GraduationYear, e.Institution) = (null, null);
        foreach (var c in copy.Certifications) c.Year = null;
        copy.MapStrings(InjectionFilter.Clean);
        copy.Skills = [.. copy.Skills.Where(s => s.Name != InjectionFilter.Removed && s.Name.Length > 0)];
        return copy;
    }

    public static bool Supported(string evidence, HashSet<string> profileWords)
    {
        var words = WordRegex().Matches(evidence.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length >= 3).ToList();
        if (words.Count == 0) return false;
        return words.Count(profileWords.Contains) >= Math.Ceiling(words.Count * MinEvidenceOverlap);
    }

    public static HashSet<string> Words(string text) =>
        WordRegex().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length >= 3).ToHashSet(StringComparer.Ordinal);

    private static string? SafeText(string? text, int max) =>
        text is null || ProtectedAttributes.FindTerm(text) is not null || InjectionFilter.Contains(text) ? null : Cut(text, max);

    private static List<string> SafeList(JsonNode? node, int max) =>
        node is JsonArray a ? [.. a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? SafeText(s, max) : null).OfType<string>().Take(5)] : [];

    /// <summary>Job text lines naming a protected attribute never reach the scoring prompt (rule 4).</summary>
    public static string WithoutProtectedAttributes(string? text) =>
        string.Join('\n', (text ?? "").Split('\n').Where(line => ProtectedAttributes.FindTerm(line) is null));

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    [GeneratedRegex(@"[\p{L}\p{N}#+]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();
}
