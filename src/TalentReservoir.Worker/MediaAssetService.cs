using TalentReservoir.Infrastructure.Media;

namespace TalentReservoir.Worker;

/// <summary>Processes uploaded branding images every 5 s: ClamAV, then the extractor (ADR 0007).</summary>
public sealed partial class MediaAssetService(IServiceScopeFactory scopes, ILogger<MediaAssetService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                int done;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    done = await scope.ServiceProvider.GetRequiredService<MediaAssetProcessor>().ProcessDueAsync(stoppingToken);
                } while (done == MediaAssetProcessor.BatchSize && !stoppingToken.IsCancellationRequested);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                Log.Failed(logger, e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "Media processing pass failed ({Error}).")]
        public static partial void Failed(ILogger logger, string error);
    }
}
