using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Files;

namespace TalentReservoir.Worker;

/// <summary>From 02:00 in each org's time zone: archive and purge stored files per the org's policy (doc 03 §8).</summary>
public sealed partial class FileLifecycleService(IServiceScopeFactory scopes, ILogger<FileLifecycleService> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(4); // per org and pass; the next pass continues

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            try
            {
                List<Guid> orgs;
                await using (var scope = scopes.CreateAsyncScope())
                    orgs = await scope.ServiceProvider.GetRequiredService<FileLifecycleDue>().OrgsAsync(stoppingToken);
                foreach (var org in orgs)
                {
                    try
                    {
                        await using var work = scopes.CreateAsyncScope();
                        work.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
                        await work.ServiceProvider.GetRequiredService<FileLifecycleSweep>().RunAsync(Budget, stoppingToken);
                    }
                    catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                    {
                        Log.PassFailed(logger, org, e.GetType().Name);
                    }
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                Log.PassFailed(logger, Guid.Empty, e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "File lifecycle pass for org {OrgId} failed ({Error}); retrying in 5 minutes.")]
        public static partial void PassFailed(ILogger logger, Guid orgId, string error);
    }
}
