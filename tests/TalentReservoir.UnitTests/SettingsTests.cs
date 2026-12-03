using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.UnitTests;

public class SettingsTests
{
    private const string Secret = "S3CR3T-VALUE-123";

    private static TalentReservoirSettings Build() => TalentReservoirSettings.From(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TALENT_RESERVOIR_DB_APP"] = "Host=db;Username=app",
            ["TALENT_RESERVOIR_DB_APP_PASSWORD"] = Secret,
            ["TALENT_RESERVOIR_MEILI_KEY"] = Secret,
            ["TALENT_RESERVOIR_S3_ACCESS_KEY"] = Secret,
            ["TALENT_RESERVOIR_S3_SECRET_KEY"] = Secret,
            ["TALENT_RESERVOIR_GARAGE_ADMIN_TOKEN"] = Secret,
            ["TALENT_RESERVOIR_DP_CERT_PASSWORD"] = Secret,
        }).Build());

    [Fact]
    public void Secrets_never_appear_in_json_or_ToString()
    {
        var s = Build();
        Assert.Contains(Secret, s.DbApp, StringComparison.Ordinal); // loaded...
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(s), StringComparison.Ordinal); // ...but never serialised
        Assert.DoesNotContain(Secret, s.ToString(), StringComparison.Ordinal);
    }
}
