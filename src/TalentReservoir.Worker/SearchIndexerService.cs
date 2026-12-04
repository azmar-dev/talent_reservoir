using TalentReservoir.Infrastructure.Search;

namespace TalentReservoir.Worker;

/// <summary>Keeps the search index fresh from search_outbox (doc 05 §4: polled every 500 ms, freshness &lt; 5 s).</summary>
public sealed class SearchIndexerService(SearchIndexer indexer) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        await indexer.RunLoopAsync(stoppingToken);
    }
}
