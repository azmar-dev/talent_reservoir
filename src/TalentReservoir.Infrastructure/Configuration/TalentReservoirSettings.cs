using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace TalentReservoir.Infrastructure.Configuration;

/// <summary>
/// All settings come from TALENT_RESERVOIR_* environment variables; secrets from *_FILE.
/// Secret-bearing members are excluded from JSON and ToString so they can never be logged by accident.
/// </summary>
public sealed class TalentReservoirSettings
{
    public const string Prefix = "TALENT_RESERVOIR_";

    [JsonIgnore] public string DbApp { get; init; } = "";
    [JsonIgnore] public string? DbOwner { get; init; }
    public required Uri MeiliUrl { get; init; }
    [JsonIgnore] public string? MeiliKey { get; init; }
    public required Uri S3Endpoint { get; init; }
    public required string S3Region { get; init; }
    [JsonIgnore] public string? S3AccessKey { get; init; }
    [JsonIgnore] public string? S3SecretKey { get; init; }
    public Uri? GarageAdminUrl { get; init; }
    [JsonIgnore] public string? GarageAdminToken { get; init; }
    public required Uri Clamd { get; init; }
    public required Uri ExtractorUrl { get; init; }
    public string? DataProtectionKeysPath { get; init; }
    public string? DataProtectionCertPath { get; init; }
    [JsonIgnore] public string? DataProtectionCertPassword { get; init; }
    public Uri? SeqUrl { get; init; }
    public TimeSpan HealthStaleAfter { get; init; } = TimeSpan.FromSeconds(90);

    public override string ToString() =>
        $"{nameof(TalentReservoirSettings)} {{ Meili = {MeiliUrl}, S3 = {S3Endpoint}, Clamd = {Clamd}, Extractor = {ExtractorUrl} }}";

    public static readonly string[] Buckets = ["cv-quarantine", "cv-clean", "cv-archive", "media"];

    public static TalentReservoirSettings From(IConfiguration configuration)
    {
        string? Get(string key) => configuration[Prefix + key];

        return new TalentReservoirSettings
        {
            DbApp = WithPassword(Get("DB_APP") ?? throw Missing("DB_APP"), SecretValue.Read(Get, "DB_APP_PASSWORD")),
            DbOwner = Get("DB_OWNER") is { } owner ? WithPassword(owner, SecretValue.Read(Get, "DB_OWNER_PASSWORD")) : null,
            MeiliUrl = new Uri(Get("MEILI_URL") ?? "http://meilisearch:7700"),
            MeiliKey = SecretValue.Read(Get, "MEILI_KEY"),
            S3Endpoint = new Uri(Get("S3_ENDPOINT") ?? "http://garage:3900"),
            S3Region = Get("S3_REGION") ?? "garage",
            S3AccessKey = SecretValue.Read(Get, "S3_ACCESS_KEY"),
            S3SecretKey = SecretValue.Read(Get, "S3_SECRET_KEY"),
            GarageAdminUrl = Get("GARAGE_ADMIN_URL") is { } g ? new Uri(g) : null,
            GarageAdminToken = SecretValue.Read(Get, "GARAGE_ADMIN_TOKEN"),
            Clamd = new Uri(Get("CLAMD") ?? "tcp://clamd:3310"),
            ExtractorUrl = new Uri(Get("EXTRACTOR_URL") ?? "http://extractor:8000"),
            DataProtectionKeysPath = Get("DP_KEYS_PATH"),
            DataProtectionCertPath = Get("DP_CERT_PATH"),
            DataProtectionCertPassword = SecretValue.Read(Get, "DP_CERT_PASSWORD"),
            SeqUrl = Get("SEQ_URL") is { Length: > 0 } seq ? new Uri(seq) : null,
            HealthStaleAfter = int.TryParse(Get("HEALTH_STALE_SECONDS"), out var s) ? TimeSpan.FromSeconds(s) : TimeSpan.FromSeconds(90),
        };
    }

    private static string WithPassword(string connectionString, string? password)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        if (password is not null) b.Password = password;
        return b.ConnectionString;
    }

    private static InvalidOperationException Missing(string key) => new($"Missing required setting {Prefix}{key}.");
}
