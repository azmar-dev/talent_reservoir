using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Llm;

namespace TalentReservoir.Worker;

/// <summary>Submits and polls provider batches for backlog work (ADR 0015), one org at a time.</summary>
public sealed partial class LlmBatchService(IServiceScopeFactory scopes, ILogger<LlmBatchService> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            try
            {
                List<Guid> orgs;
                await using (var scope = scopes.CreateAsyncScope())
                    orgs = await scope.ServiceProvider.GetRequiredService<LlmBatchOrgs>().WithWorkAsync(stoppingToken);
                foreach (var org in orgs)
                {
                    try
                    {
                        await using var work = scopes.CreateAsyncScope();
                        work.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
                        await work.ServiceProvider.GetRequiredService<LlmBatchProcessor>().RunAsync(stoppingToken);
                    }
                    catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                    {
                        Log.PassFailed(logger, e.GetType().Name); // the other orgs still get their pass
                    }
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                Log.PassFailed(logger, e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "An AI batch pass failed ({Error}); retrying next minute.")]
        public static partial void PassFailed(ILogger logger, string error);
    }
}
