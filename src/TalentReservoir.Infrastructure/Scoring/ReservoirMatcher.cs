using Microsoft.EntityFrameworkCore;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Scoring;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Scoring;

public sealed record ReservoirMatch(Guid CandidateId, string Code, string? Headline, int Score, int Rating, bool KnockoutFailed, short? QualityScore,
    int Met, int Unknown);

/// <summary>
/// "Find matches in reservoir" (doc 04 §6): the deterministic pass over every live candidate's primary CV, no LLM.
/// Read in batches; only the top <c>limit</c> are kept in memory.
/// </summary>
public sealed class ReservoirMatcher(AppDbContext db, SkillKeys skillKeys)
{
    public const int Batch = 500;

    public async Task<List<ReservoirMatch>> FindAsync(Rubric rubric, int limit, CancellationToken ct)
    {
        var top = new List<ReservoirMatch>();
        if (rubric.Criteria.Count == 0) return top;
        var after = Guid.Empty;
        while (true)
        {
            var rows = await (from c in db.Candidates.AsNoTracking()
                              join d in db.CvDocuments.AsNoTracking() on c.PrimaryDocumentId equals d.Id
                              where c.MergedIntoId == null && c.Status == CandidateStatus.Active && c.Id.CompareTo(after) > 0
                                    && d.ExtractionStatus == ExtractionStatus.Done && d.ExtractionJson != null
                              orderby c.Id
                              select new { c.Id, c.Code, c.Headline, c.GeneralQualityScore, d.ExtractionJson }).Take(Batch).ToListAsync(ct);
            if (rows.Count == 0) break;
            after = rows[^1].Id;
            var profiles = rows.Select(r => (Row: r, Profile: ApplicationScorer.ForScoring(CvProfile.FromJson(r.ExtractionJson!)))).ToList();
            var keys = await skillKeys.ForAsync(profiles.SelectMany(p => p.Profile.Skills.Select(s => s.Name))
                .Concat(rubric.Criteria.Where(c => c.Kind == RubricKind.Skill).Select(c => c.Value ?? "")), ct);
            foreach (var (row, profile) in profiles)
            {
                var results = RubricMatcher.Evaluate(rubric, MatchProfile.From(profile, keys), keys);
                var (score, rating, failed) = FitScore.Compute(results, rubric.Knockout);
                if (score is null) continue;
                top.Add(new ReservoirMatch(row.Id, row.Code, row.Headline, score.Value, rating!.Value, failed, row.GeneralQualityScore,
                    results.Count(r => r.Status == CriterionStatus.Met), results.Count(r => r.Status == CriterionStatus.Unknown)));
            }
            top = [.. Order(top).Take(limit)];
            if (rows.Count < Batch) break;
        }
        return [.. Order(top)];
    }

    private static IEnumerable<ReservoirMatch> Order(IEnumerable<ReservoirMatch> m) =>
        m.OrderBy(x => x.KnockoutFailed).ThenByDescending(x => x.Score).ThenByDescending(x => x.QualityScore ?? -1).ThenBy(x => x.Code, StringComparer.Ordinal);
}
