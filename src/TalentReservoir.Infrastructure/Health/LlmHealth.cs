using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Health;

/// <summary>The Worker's "llm" dependency status (ADR 0004, ADR 0012).</summary>
public static class LlmHealth
{
    /// <summary>
    /// AI providers across orgs (ADR 0012), from counts only: none routed for extraction, a routed provider whose test
    /// failed, or mostly failing calls in the last hour make it Degraded. The app keeps working; AI work waits.
    /// </summary>
    public static async Task<HealthCheckResult> CheckAsync(AppDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddHours(-1);
        var counts = await db.Database.SqlQuery<LlmCounts>($"""
            SELECT
              (SELECT count(*)::int FROM llm_routes r JOIN llm_providers p ON p.id = r.provider_id AND p.enabled
                 WHERE r.purpose = 'extraction') AS routed,
              (SELECT count(*)::int FROM llm_routes r JOIN llm_providers p ON p.id = r.provider_id AND p.enabled
                 WHERE p.test_status = 'Failed') AS failed_tests,
              (SELECT count(*)::int FROM llm_usage u WHERE u.at >= {since}) AS calls,
              (SELECT count(*)::int FROM llm_usage u WHERE u.at >= {since} AND NOT u.valid) AS invalid
            """).SingleAsync(ct);
        if (counts.Routed == 0) return HealthCheckResult.Degraded("No AI provider is routed for extraction: AI work waits (Admin → AI).");
        if (counts.FailedTests > 0) return HealthCheckResult.Degraded("A routed AI provider failed its last test (Admin → AI).");
        if (counts.Calls >= 5 && counts.Invalid * 2 > counts.Calls) return HealthCheckResult.Degraded("Most AI answers in the last hour were invalid.");
        return HealthCheckResult.Healthy($"AI extraction routed; {counts.Calls} calls in the last hour.");
    }

    public sealed record LlmCounts(int Routed, int FailedTests, int Calls, int Invalid);
}
