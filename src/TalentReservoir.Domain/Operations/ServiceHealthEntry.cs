namespace TalentReservoir.Domain.Operations;

/// <summary>
/// Last known state of a dependency the API cannot reach itself (clamd, extractor, LLM) or of the
/// Worker itself. Written by the Worker, read by the API's readiness check (ADR 0004). System table, no org.
/// </summary>
public sealed class ServiceHealthEntry
{
    public required string Name { get; set; }
    public required string Status { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public required string ReportedBy { get; set; }
}

public static class ServiceHealthStatus
{
    public const string Healthy = "Healthy";
    public const string Degraded = "Degraded";
    public const string Unhealthy = "Unhealthy";
}
