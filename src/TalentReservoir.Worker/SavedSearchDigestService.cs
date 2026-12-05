using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Search;

namespace TalentReservoir.Worker;

/// <summary>Every 15 minutes: the saved-search digest for users whose local morning has come (ADR 0020).</summary>
public sealed partial class SavedSearchDigestService(IServiceScopeFactory scopes, ILogger<SavedSearchDigestService> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            try
            {
                List<Guid> orgs;
                await using (var scope = scopes.CreateAsyncScope())
                    orgs = await scope.ServiceProvider.GetRequiredService<SavedSearchDigestDue>().OrgsAsync(stoppingToken);
                foreach (var org in orgs)
                {
                    try
                    {
                        await using var work = scopes.CreateAsyncScope();
                        work.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
                        await work.ServiceProvider.GetRequiredService<SavedSearchDigest>().RunAsync(stoppingToken);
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
        [LoggerMessage(Level = LogLevel.Warning, Message = "Saved-search digest pass for org {OrgId} failed ({Error}); retrying in 15 minutes.")]
        public static partial void PassFailed(ILogger logger, Guid orgId, string error);
    }
}
