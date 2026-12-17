using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Messaging;

namespace TalentReservoir.Worker;

/// <summary>
/// Polls the system_emails outbox every 10 s (doc 06 §1, ADR 0003), and sends any "Send test email" an admin asked for
/// on Admin → System email (ADR 0029), each under its org's tenant.
/// </summary>
public sealed partial class EmailOutboxService(IServiceScopeFactory scopes, ILogger<EmailOutboxService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                int sent;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    sent = await scope.ServiceProvider.GetRequiredService<OutboxEmailDispatcher>().DispatchDueAsync(stoppingToken);
                } while (sent == OutboxEmailDispatcher.BatchSize && !stoppingToken.IsCancellationRequested);
                await RunTestsAsync(stoppingToken); // after the outbox, so a slow test never delays a password reset
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                Log.Failed(logger, e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunTestsAsync(CancellationToken ct)
    {
        List<Guid> orgs;
        await using (var scope = scopes.CreateAsyncScope())
            orgs = await scope.ServiceProvider.GetRequiredService<EmailTestDue>().OrgsAsync(ct);
        foreach (var org in orgs)
        {
            await using var work = scopes.CreateAsyncScope();
            work.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
            await work.ServiceProvider.GetRequiredService<EmailSettingsTester>().TestAsync(ct);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "Email outbox pass failed ({Error}).")]
        public static partial void Failed(ILogger logger, string error);
    }
}
