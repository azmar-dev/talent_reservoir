using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Jobs;

/// <summary>
/// Finds job codes in a subject and resolves them to the current org's jobs (ADR 0008 §3). Shared by the
/// subject tester in the API and by live mail attribution in the Worker (doc 03 §1.4).
/// </summary>
public sealed class JobCodeResolver(AppDbContext db, ITenantContext tenant)
{
    private List<string>? _prefixes;

    public async Task<IReadOnlyList<ResolvedJobCode>> ResolveAsync(string? subject, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject)) return [];
        var matches = JobCodeMatcher.Find(subject, await PrefixesAsync(ct));
        if (matches.Count == 0) return [];

        var keys = matches.Select(m => m.Year * 1_000_000 + m.Seq).ToList();
        var jobs = await db.Jobs.AsNoTracking().Where(j => keys.Contains(j.CodeYear * 1_000_000 + j.CodeSeq)).ToListAsync(ct);
        var resolved = new List<ResolvedJobCode>();
        foreach (var m in matches)
        {
            // Each prefix numbers its own jobs (ADR 0026), so the prefix is part of the key. The written prefix wins;
            // a prefix that names no such job (mistyped) still finds the job when exactly one open job has that number.
            var same = jobs.Where(j => j.CodeYear == m.Year && j.CodeSeq == m.Seq).ToList();
            var job = same.FirstOrDefault(j => string.Equals(j.CodePrefix, m.Prefix, StringComparison.Ordinal));
            JobMatch match;
            if (job is not null)
                match = m.CheckValid ? JobMatch.Exact : job.Status == JobStatus.Open ? JobMatch.Probable : JobMatch.None;
            else if (same.Where(j => j.Status == JobStatus.Open).ToList() is [var only])
                (job, match) = (only, JobMatch.Probable);
            else continue;
            if (match != JobMatch.None)
                resolved.Add(new ResolvedJobCode(m.Canonical, job.Id, job.Code, job.Title, job.Status, match));
        }
        return resolved;
    }

    /// <summary>
    /// The best single attribution for a message: the subject first, then the body snippet (doc 03 §1.4).
    /// Several different jobs at the same confidence are ambiguous and give no match.
    /// </summary>
    public async Task<ResolvedJobCode?> AttributeAsync(string? subject, string? body, CancellationToken ct)
    {
        foreach (var text in new[] { subject, body })
        {
            var found = await ResolveAsync(text, ct);
            if (found.Count == 0) continue;
            var best = found.Where(f => f.Match == JobMatch.Exact).ToList() is { Count: > 0 } exact ? exact : found.ToList();
            return best.Select(f => f.JobId).Distinct().Count() == 1 ? best[0] : null;
        }
        return null;
    }

    /// <summary>Prefixes in use (cached for the scope: a sync pass resolves many messages).</summary>
    private async Task<List<string>> PrefixesAsync(CancellationToken ct)
    {
        if (_prefixes is not null) return _prefixes;
        var json = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        var prefixes = await db.Jobs.AsNoTracking().Select(j => j.CodePrefix).Distinct().ToListAsync(ct);
        prefixes.AddRange(await db.Companies.AsNoTracking().Select(c => c.JobCodePrefix).ToListAsync(ct));
        prefixes.Add(OrgSettings.FromJson(json).JobCodePrefix);
        return _prefixes = prefixes;
    }
}
