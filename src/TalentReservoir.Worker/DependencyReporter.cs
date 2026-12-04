using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Health;
using TalentReservoir.Domain.Operations;
using TalentReservoir.Infrastructure.Health;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Worker;

/// <summary>
/// Probes the sandbox dependencies the API cannot reach (clamd, extractor) and the LLM, and records
/// them plus its own heartbeat in service_health every 15 s (ADR 0004). Also touches the heartbeat
/// file used by the container health check. service_health is a system table (no org).
/// </summary>
public sealed partial class DependencyReporter(
    IServiceScopeFactory scopes, SandboxProbes probes, IClock clock, ILogger<DependencyReporter> logger) : BackgroundService
{
    public static readonly string HeartbeatFile = Path.Combine(Path.GetTempPath(), "talent-reservoir-worker.heartbeat");
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private readonly string _instance = Environment.MachineName;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await ReportOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogReportFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task ReportOnceAsync(CancellationToken ct)
    {
        var results = new Dictionary<string, HealthCheckResult>
        {
            [DependencyNames.Clamd] = await probes.ClamdAsync(ct),
            [DependencyNames.Extractor] = await probes.ExtractorAsync(ct),
            [DependencyNames.Worker] = HealthCheckResult.Healthy("Running."),
        };

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        results[DependencyNames.Llm] = await Infrastructure.Health.LlmHealth.CheckAsync(db, clock.UtcNow, ct);
        var now = clock.UtcNow;
        foreach (var (name, result) in results)
        {
            var status = result.Status.ToString();
            var description = Truncate(result.Description, 500);
            // Parameterised upsert (no string concatenation).
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO service_health (name, status, description, checked_at, reported_by)
                VALUES ({name}, {status}, {description}, {now}, {_instance})
                ON CONFLICT (name) DO UPDATE SET status = EXCLUDED.status, description = EXCLUDED.description,
                    checked_at = EXCLUDED.checked_at, reported_by = EXCLUDED.reported_by
                """, ct);
            if (result.Status != HealthStatus.Healthy && name != DependencyNames.Llm)
                LogUnhealthy(logger, name, status);
        }

        await File.WriteAllTextAsync(HeartbeatFile, now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ct);
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dependency {Dependency} is {Status}.")]
    private static partial void LogUnhealthy(ILogger logger, string dependency, string status);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not record dependency health.")]
    private static partial void LogReportFailed(ILogger logger, Exception ex);
}
