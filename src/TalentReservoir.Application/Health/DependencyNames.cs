namespace TalentReservoir.Application.Health;

/// <summary>Names of the dependencies reported by /health/ready.</summary>
public static class DependencyNames
{
    public const string Postgres = "postgres";
    public const string Meilisearch = "meilisearch";
    public const string ObjectStorage = "object-storage";
    public const string Worker = "worker";
    public const string Clamd = "clamd";
    public const string Extractor = "extractor";
    public const string Llm = "llm";

    /// <summary>Reported by the Worker into service_health (ADR 0004).</summary>
    public static readonly string[] WorkerReported = [Worker, Clamd, Extractor, Llm];
}
