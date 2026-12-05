using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Social;

namespace TalentReservoir.Worker;

/// <summary>Every minute: queue scheduled posts that are due and the daily Facebook/LinkedIn checks (doc 07), one org at a time.</summary>
public sealed partial class SocialService(IServiceScopeFactory scopes, ILogger<SocialService> logger) : BackgroundService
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
                    orgs = await scope.ServiceProvider.GetRequiredService<SocialDue>().OrgsAsync(stoppingToken);
                foreach (var org in orgs)
                {
                    try
                    {
                        await using var work = scopes.CreateAsyncScope();
                        work.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
                        await work.ServiceProvider.GetRequiredService<SocialSweep>().RunAsync(stoppingToken);
                    }
                    catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                    {
                        Log.PassFailed(logger, e.GetType().Name);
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
        [LoggerMessage(Level = LogLevel.Warning, Message = "A social publishing pass failed ({Error}); retrying next minute.")]
        public static partial void PassFailed(ILogger logger, string error);
    }
}
