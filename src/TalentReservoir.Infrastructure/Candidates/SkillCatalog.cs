using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Candidates;

/// <summary>
/// Skills canonicalization (doc 04 §4): exact name (case-insensitive), then a synonym's canonical skill, then trigram
/// similarity ≥ 0.85, else a new skill. Raw SQL (allow-listed in SystemJobs): org_id always from the tenant context.
/// </summary>
public sealed class SkillCatalog(AppDbContext db, ITenantContext tenant, IIdGenerator ids, IClock clock)
{
    public const double MinSimilarity = 0.85;

    public static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var v = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim('.', ',', ';', ':', '-', '•');
        return v.Length is 0 or > Skill.MaxNameLength ? null : v;
    }

    /// <summary>Canonical skill id per cleaned name.</summary>
    public async Task<Dictionary<string, Guid>> ResolveAsync(IEnumerable<string> names, CancellationToken ct)
    {
        var result = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Select(Clean).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            result[name] = await ResolveOneAsync(name, ct);
        return result;
    }

    private async Task<Guid> ResolveOneAsync(string name, CancellationToken ct)
    {
        var exact = await db.Skills.AsNoTracking().Where(s => s.Name == name).Select(s => new { s.Id, s.CanonicalId }).FirstOrDefaultAsync(ct);
        if (exact is not null) return exact.CanonicalId ?? exact.Id;

        var orgId = tenant.OrgId;
        var similar = await db.Database.SqlQuery<Guid>($"""
            SELECT coalesce(canonical_id, id) AS "Value" FROM skills
            WHERE org_id = {orgId} AND name::text % {name} AND similarity(name::text, {name}) >= {MinSimilarity}
            ORDER BY similarity(name::text, {name}) DESC, name LIMIT 1
            """).ToListAsync(ct);
        if (similar.Count == 1) return similar[0];

        var id = ids.NewId();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO skills (id, org_id, name, created_at) VALUES ({id}, {orgId}, {name}, {clock.UtcNow})
            ON CONFLICT (org_id, name) DO NOTHING
            """, ct);
        var row = await db.Skills.AsNoTracking().Where(s => s.Name == name).Select(s => new { s.Id, s.CanonicalId }).SingleAsync(ct);
        return row.CanonicalId ?? row.Id;
    }

    /// <summary>
    /// Admin skills merge: <paramref name="fromId"/> becomes a synonym of <paramref name="intoId"/>'s canonical skill,
    /// its synonyms follow, and candidates' rows move over. Returns the candidates whose skills changed, or null when
    /// the merge is not possible (unknown skill, or the same canonical skill).
    /// </summary>
    public async Task<List<Guid>?> MergeAsync(Guid fromId, Guid intoId, CancellationToken ct)
    {
        var from = await db.Skills.SingleOrDefaultAsync(s => s.Id == fromId, ct);
        var into = await db.Skills.AsNoTracking().SingleOrDefaultAsync(s => s.Id == intoId, ct);
        if (from is null || into is null) return null;
        var target = into.CanonicalId ?? into.Id;
        var source = from.CanonicalId ?? from.Id;
        if (target == source) return null;

        var affected = await db.CandidateSkills.Where(x => x.SkillId == source).Select(x => x.CandidateId).ToListAsync(ct);
        var both = await db.CandidateSkills.Where(x => x.SkillId == target && affected.Contains(x.CandidateId)).Select(x => x.CandidateId).ToListAsync(ct);
        await db.CandidateSkills.Where(x => x.SkillId == source && both.Contains(x.CandidateId)).ExecuteDeleteAsync(ct);
        await db.CandidateSkills.Where(x => x.SkillId == source).ExecuteUpdateAsync(u => u.SetProperty(x => x.SkillId, target), ct);
        await db.Skills.Where(x => x.CanonicalId == source).ExecuteUpdateAsync(u => u.SetProperty(x => x.CanonicalId, target), ct);
        await db.Skills.Where(x => x.Id == source).ExecuteUpdateAsync(u => u.SetProperty(x => x.CanonicalId, target), ct);
        return affected;
    }
}
