using Microsoft.EntityFrameworkCore;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Search;

/// <summary>
/// The orgs that have any alerting saved search: a system query across orgs (SystemJobs.AllowList) returning org ids
/// only. Each org's digest then runs under its tenant (ADR 0020).
/// </summary>
public sealed class SavedSearchDigestDue(AppDbContext db)
{
    public Task<List<Guid>> OrgsAsync(CancellationToken ct) =>
        db.SavedSearches.IgnoreQueryFilters().AsNoTracking().Where(s => s.AlertEnabled).Select(s => s.OrgId).Distinct().ToListAsync(ct);
}
