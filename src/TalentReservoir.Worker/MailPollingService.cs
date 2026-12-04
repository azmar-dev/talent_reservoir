using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Mail;

namespace TalentReservoir.Worker;

/// <summary>
/// Polls enabled mail sources (doc 03 §1.1): every 15 s it claims the sources whose next poll is due (each
/// source's own interval, default 60 s) and syncs each under its tenant. Also runs requested connection tests
/// every 2 s, so "Test connection" answers quickly (ADR 0003, ADR 0009).
/// </summary>
public sealed partial class MailPollingService(IServiceScopeFactory scopes, ILogger<MailPollingService> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);
    private const int SyncEveryTicks = 7; // ≈ 15 s
    private const int MaxSourcesPerPass = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        var tick = 0;
        do
        {
            await RunSafelyAsync(RunTestsAsync, "tests", stoppingToken);
            if (tick++ % SyncEveryTicks == 0) await RunSafelyAsync(RunSyncsAsync, "sync", stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunSafelyAsync(Func<CancellationToken, Task> pass, string name, CancellationToken ct)
    {
        try
        {
            await pass(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log.PassFailed(logger, name, e.GetType().Name);
        }
    }

    private async Task RunTestsAsync(CancellationToken ct)
    {
        List<MailSourceClaimer.Claimed> claimed;
        await using (var scope = scopes.CreateAsyncScope())
            claimed = await scope.ServiceProvider.GetRequiredService<MailSourceClaimer>().ClaimTestsAsync(MaxSourcesPerPass, ct);
        foreach (var item in claimed)
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(item.OrgId);
            await scope.ServiceProvider.GetRequiredService<MailSourceTester>().TestAsync(item.Id, ct);
        }
    }

    private async Task RunSyncsAsync(CancellationToken ct)
    {
        List<MailSourceClaimer.Claimed> claimed;
        await using (var scope = scopes.CreateAsyncScope())
            claimed = await scope.ServiceProvider.GetRequiredService<MailSourceClaimer>().ClaimSyncsAsync(MaxSourcesPerPass, ct);
        foreach (var item in claimed)
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(item.OrgId);
            await scope.ServiceProvider.GetRequiredService<MailSyncer>().SyncAsync(item.Id, ct);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "Mail {Pass} pass failed ({Error}).")]
        public static partial void PassFailed(ILogger logger, string pass, string error);
    }
}
