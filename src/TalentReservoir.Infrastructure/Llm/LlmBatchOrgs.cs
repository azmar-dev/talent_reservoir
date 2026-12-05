using Microsoft.EntityFrameworkCore;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>Named system job (rule 14): the orgs that have batch work, across tenants. Only reads ids.</summary>
public sealed class LlmBatchOrgs(AppDbContext db)
{
    public async Task<List<Guid>> WithWorkAsync(CancellationToken ct)
    {
        var queued = await db.LlmBatchItems.IgnoreQueryFilters().Where(i => i.Status == LlmBatchItemStatus.Queued).Select(i => i.OrgId).Distinct().ToListAsync(ct);
        var submitted = await db.LlmBatches.IgnoreQueryFilters().Where(b => b.Status == LlmBatchStatus.Submitted).Select(b => b.OrgId).Distinct().ToListAsync(ct);
        return [.. queued.Union(submitted)];
    }
}
