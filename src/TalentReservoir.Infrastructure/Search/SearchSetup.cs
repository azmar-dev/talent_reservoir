using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.Infrastructure.Search;

public static class SearchSetup
{
    /// <summary>Search services for the API (queries), the Worker (indexer, reindex job) and the CLI (reindex).</summary>
    public static IServiceCollection AddSearch(this IServiceCollection services)
    {
        services.AddHttpClient(MeiliClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<MeiliClient>();
        services.AddSingleton<SearchIndexSettings>();
        services.AddSingleton<SearchIndexer>();
        services.AddSingleton<SearchReindexer>();
        services.AddScoped<CandidateDocumentBuilder>();
        services.AddScoped<CandidateSearch>();
        services.AddScoped<SavedSearchCounter>();
        services.AddScoped<SavedSearchDigest>();
        services.TryAddScoped<Messaging.EmailOutbox>(); // the digest queues email; the CLI host has no identity services
        services.AddScoped<SavedSearchDigestDue>();
        services.AddScoped<TextSearch>();
        return services;
    }
}

/// <summary>Admin → Pipeline "Rebuild index" (doc 05 §4): the org's documents rewritten in the live index under the index lock.</summary>
public sealed class SearchReindexStage(SearchReindexer reindexer, ITenantContext tenant) : IPipelineStage
{
    public string Kind => PipelineKinds.SearchReindex;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        if (entityId != tenant.OrgId) return StageOutcome.Done; // only ever the job's own org
        return await SearchStages.WaitingOnTroubleAsync(() => reindexer.RebuildOrgAsync(tenant.OrgId, ct), ct);
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// The <c>reindex</c> CLI: a full rebuild into <c>candidates_tmp</c> and a swap (doc 05 §4), run by the Worker, which holds
/// the master key. The queue row belongs to one org (the table requires it) but the job rebuilds every org, each under its
/// own tenant; the entity is <see cref="Guid.Empty"/>.
/// </summary>
public sealed class SearchRebuildAllStage(SearchReindexer reindexer) : IPipelineStage
{
    public string Kind => PipelineKinds.SearchRebuildAll;

    public Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct) =>
        entityId != Guid.Empty ? Task.FromResult(StageOutcome.Done) : SearchStages.WaitingOnTroubleAsync(() => reindexer.RebuildAllAsync(ct), ct);

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask;
}

internal static class SearchStages
{
    /// <summary>Meili down, the index lock busy, or the database briefly unavailable: wait and run again, never give up (review M2).</summary>
    public static async Task<StageOutcome> WaitingOnTroubleAsync(Func<Task<int>> rebuild, CancellationToken ct)
    {
        try
        {
            await rebuild();
            return StageOutcome.Done;
        }
        catch (SearchIndexBusyException)
        {
            return StageOutcome.Later(TimeSpan.FromSeconds(30), "Another rebuild is running; this one starts after it.");
        }
        catch (Exception e) when (e is MeiliException or Npgsql.NpgsqlException || (e is TimeoutException && !ct.IsCancellationRequested))
        {
            return StageOutcome.Later(TimeSpan.FromMinutes(1), "Search is unavailable; the rebuild will run when it is back.");
        }
    }
}
