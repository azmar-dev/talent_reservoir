using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Mail;

namespace TalentReservoir.Worker;

/// <summary>
/// Polls enabled mail sources (doc 03 §1.1) and runs requested connection tests (ADR 0003, ADR 0009) in two
/// independent loops, so a long sync never delays a test. Sources are claimed one at a time, so a lease is only
/// ever held for the source being worked on (review L2).
/// </summary>
public sealed partial class MailPollingService(IServiceScopeFactory scopes, ILogger<MailPollingService> logger) : BackgroundService
{
    private static readonly TimeSpan TestTick = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SyncTick = TimeSpan.FromSeconds(15);
    private const int MaxPerPass = 5;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(LoopAsync(TestTick, RunTestAsync, "tests", stoppingToken), LoopAsync(SyncTick, RunSyncAsync, "sync", stoppingToken));

    private async Task LoopAsync(TimeSpan tick, Func<CancellationToken, Task<bool>> runOne, string name, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(tick);
        do
        {
            try
            {
                for (var i = 0; i < MaxPerPass && !ct.IsCancellationRequested; i++)
                    if (!await runOne(ct)) break;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.PassFailed(logger, name, e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task<bool> RunTestAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var claimed = await scope.ServiceProvider.GetRequiredService<MailSourceClaimer>().ClaimTestsAsync(1, ct);
        if (claimed is not [var item]) return false;
        await using var work = scopes.CreateAsyncScope();
        work.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(item.OrgId);
        await work.ServiceProvider.GetRequiredService<MailSourceTester>().TestAsync(item.Id, ct);
        return true;
    }

    private async Task<bool> RunSyncAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var claimed = await scope.ServiceProvider.GetRequiredService<MailSourceClaimer>().ClaimSyncsAsync(1, ct);
        if (claimed is not [var item]) return false;
        await using var work = scopes.CreateAsyncScope();
        work.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(item.OrgId);
        await work.ServiceProvider.GetRequiredService<MailSyncer>().SyncAsync(item.Id, ct, item.Lease);
        return true;
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "Mail {Pass} pass failed ({Error}).")]
        public static partial void PassFailed(ILogger logger, string pass, string error);
    }
}
