using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Search;

/// <summary>
/// Rebuilds the index from Postgres (rule 11). <see cref="RebuildAllAsync"/> (the <c>reindex</c> CLI, run by the Worker
/// as <c>search.rebuild_all</c> because only the Worker holds the master key) builds every org into
/// <c>candidates_tmp</c> and swaps it in: zero downtime, and new settings take effect. <see cref="RebuildOrgAsync"/> (the
/// Admin button) rewrites one org's documents in the live index, then deletes that org's documents it did not write.
/// Both hold the index lock, so the outbox waits and is applied afterwards.
/// </summary>
public sealed class SearchReindexer(
    IServiceScopeFactory scopes, MeiliClient meili, SearchIndexSettings indexSettings, SearchIndexer indexer, TalentReservoirSettings settings, IClock clock)
{
    public const int BatchSize = 500;

    /// <summary>How long a rebuild waits for the index lock before giving way (the job then runs again later).</summary>
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);

    public async Task<int> RebuildAllAsync(CancellationToken ct)
    {
        await using var gate = await SearchIndexLock.AcquireAsync(settings.DbApp, LockWait, ct);
        await meili.DeleteIndexAsync(SearchSchema.TempIndex, ct);
        indexSettings.Forget(SearchSchema.TempIndex);
        await indexSettings.EnsureAsync(SearchSchema.TempIndex, force: true, ct);

        List<Guid> orgs;
        await using (var scope = scopes.CreateAsyncScope())
            orgs = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Organizations.AsNoTracking().Select(o => o.Id).ToListAsync(ct);
        var stamp = clock.UtcNow.ToUnixTimeMilliseconds();
        var total = 0;
        foreach (var org in orgs) total += await WriteOrgAsync(org, SearchSchema.TempIndex, stamp, ct);

        await indexSettings.EnsureAsync(SearchSchema.Index, force: false, ct); // the swap needs both indexes
        await meili.WaitAsync(await meili.SwapAsync(SearchSchema.Index, SearchSchema.TempIndex, ct), ct);
        await meili.DeleteIndexAsync(SearchSchema.TempIndex, ct); // the old index, now under the temporary name
        indexSettings.Forget(SearchSchema.Index);
        indexSettings.Forget(SearchSchema.TempIndex);
        return total;
    }

    public async Task<int> RebuildOrgAsync(Guid orgId, CancellationToken ct)
    {
        await using var gate = await SearchIndexLock.AcquireAsync(settings.DbApp, LockWait, ct);
        await indexSettings.EnsureAsync(SearchSchema.Index, force: false, ct);
        var stamp = clock.UtcNow.ToUnixTimeMilliseconds();
        var total = await WriteOrgAsync(orgId, SearchSchema.Index, stamp, ct);
        var filter = $"org_id = \"{orgId}\" AND indexed_at < {stamp.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        await meili.WaitAsync(await meili.DeleteByFilterAsync(SearchSchema.Index, filter, ct), ct);
        return total;
    }

    private async Task<int> WriteOrgAsync(Guid orgId, string index, long stamp, CancellationToken ct)
    {
        var total = 0;
        Guid? after = null;
        while (true)
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(orgId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var query = db.Candidates.AsNoTracking().Where(c => c.MergedIntoId == null);
            if (after is { } a) query = query.Where(c => c.Id.CompareTo(a) > 0);
            var ids = await query.OrderBy(c => c.Id).Select(c => c.Id).Take(BatchSize).ToListAsync(ct);
            if (ids.Count == 0) return total;
            var (documents, _) = await scope.ServiceProvider.GetRequiredService<CandidateDocumentBuilder>().BuildAsync(ids, stamp, ct);
            await indexer.WriteAsync(index, documents, TimeSpan.FromMinutes(10), ct);
            total += documents.Count;
            after = ids[^1];
        }
    }
}
