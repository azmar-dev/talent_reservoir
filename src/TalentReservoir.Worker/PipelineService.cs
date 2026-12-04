using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.Worker;

/// <summary>
/// Runs the threat pipeline stages (doc 01 §3): for each job kind, as many independent loops as its configured
/// worker count. Each loop takes one job at a time and sleeps briefly when its queue is empty.
/// </summary>
public sealed partial class PipelineService(PipelineRunner runner, PipelineSettings settings, ILogger<PipelineService> logger) : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(2);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerId = PipelineScheduler.WorkerId();
        var loops = PipelineKinds.All
            .SelectMany(kind => Enumerable.Range(0, settings.WorkersFor(kind)).Select(_ => LoopAsync(kind, workerId, stoppingToken)))
            .ToList();
        return Task.WhenAll(loops);
    }

    private async Task LoopAsync(string kind, string workerId, CancellationToken ct)
    {
        await Task.Yield();
        while (!ct.IsCancellationRequested)
        {
            bool worked;
            try
            {
                worked = await runner.RunNextAsync(kind, workerId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                Log.LoopFailed(logger, kind, e.GetType().Name);
                worked = false;
            }
            if (worked) continue;
            try
            {
                await Task.Delay(Idle + TimeSpan.FromMilliseconds(Random.Shared.Next(500)), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Pipeline {Kind} loop pass failed ({Error}); continuing.")]
        public static partial void LoopFailed(ILogger logger, string kind, string error);
    }
}
