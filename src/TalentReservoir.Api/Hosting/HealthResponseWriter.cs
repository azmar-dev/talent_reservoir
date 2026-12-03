using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace TalentReservoir.Api.Hosting;

/// <summary>
/// JSON body for /health/ready. Exception details are never written (they can contain host names or
/// connection details); the check's description is enough to act on.
/// </summary>
public static class HealthResponseWriter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    /// <param name="details">Per-dependency details go to signed-in Admins only (review L4); others get the overall status.</param>
    public static Task WriteAsync(HttpContext context, HealthReport report, bool details)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        var body = new HealthReportDto(
            report.Status.ToString(),
            (long)report.TotalDuration.TotalMilliseconds,
            DateTimeOffset.UtcNow,
            !details ? null : report.Entries.Select(e => new DependencyDto(
                e.Key,
                e.Value.Status.ToString(),
                e.Value.Description,
                (long)e.Value.Duration.TotalMilliseconds,
                e.Value.Data.Count == 0 ? null : e.Value.Data.ToDictionary(d => d.Key, d => d.Value))).ToList());
        return context.Response.WriteAsync(JsonSerializer.Serialize(body, Json));
    }

    public sealed record HealthReportDto(string Status, long TotalDurationMs, DateTimeOffset CheckedAt, IReadOnlyList<DependencyDto>? Dependencies);

    public sealed record DependencyDto(string Name, string Status, string? Description, long DurationMs, IReadOnlyDictionary<string, object>? Data);
}
