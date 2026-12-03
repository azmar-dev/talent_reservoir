using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Operations;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Health;

/// <summary>
/// Reads a dependency state the Worker reported into service_health (ADR 0004). A report older than
/// TALENT_RESERVOIR_HEALTH_STALE_SECONDS counts as Unhealthy (the Worker may be down).
/// </summary>
public sealed class WorkerReportedHealthCheck(AppDbContext db, IClock clock, TalentReservoirSettings settings) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var name = context.Registration.Name;
        ServiceHealthEntry? entry;
        try
        {
            entry = await db.ServiceHealth.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Cannot read Worker reports from Postgres.", ex);
        }

        if (entry is null)
            return HealthCheckResult.Unhealthy("No report from the Worker yet.");

        var age = clock.UtcNow - entry.CheckedAt;
        var data = new Dictionary<string, object> { ["checkedAt"] = entry.CheckedAt, ["reportedBy"] = entry.ReportedBy };
        if (age > settings.HealthStaleAfter)
            return HealthCheckResult.Unhealthy($"Last Worker report is stale ({(int)age.TotalSeconds}s old).", data: data);

        return entry.Status switch
        {
            ServiceHealthStatus.Healthy => HealthCheckResult.Healthy(entry.Description, data),
            ServiceHealthStatus.Degraded => HealthCheckResult.Degraded(entry.Description, data: data),
            _ => HealthCheckResult.Unhealthy(entry.Description, data: data),
        };
    }
}
