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
    public void Api_and_migrate_ignore_system_email_settings_from_env_file()
    {
        // .env holds the Worker's email settings; compose blanks them in api/migrate, where the secret file is not mounted.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TALENT_RESERVOIR_DB_APP"] = "Host=db;Username=app",
                ["TALENT_RESERVOIR_EMAIL_TRANSPORT"] = "graph",
                ["TALENT_RESERVOIR_GRAPH_MAIL_TENANT_ID"] = "tenant",
                ["TALENT_RESERVOIR_GRAPH_MAIL_CLIENT_ID"] = "client",
                ["TALENT_RESERVOIR_GRAPH_MAIL_CLIENT_SECRET_FILE"] = "/run/secrets/graph_mail_client_secret",
                ["TALENT_RESERVOIR_GRAPH_MAIL_SENDER"] = "no-reply@example.test",
                ["TALENT_RESERVOIR_SMTP_HOST"] = "smtp.example.test",
                ["TALENT_RESERVOIR_SMTP_PASSWORD_FILE"] = "/run/secrets/smtp_password",
                ["TALENT_RESERVOIR_SMTP_FROM"] = "no-reply@example.test",
            })
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TALENT_RESERVOIR_GRAPH_MAIL_TENANT_ID"] = "",
                ["TALENT_RESERVOIR_GRAPH_MAIL_CLIENT_SECRET_FILE"] = "",
                ["TALENT_RESERVOIR_SMTP_HOST"] = "",
                ["TALENT_RESERVOIR_SMTP_PASSWORD_FILE"] = "",
            })
            .Build();
        var s = TalentReservoirSettings.From(config, allowPlainSecrets: false);
        Assert.Null(s.GraphMail);
        Assert.Null(s.Smtp);
    }

    [Fact]
    public void Secrets_never_appear_in_json_or_ToString()
    {
        var s = Build();
        Assert.Contains(Secret, s.DbApp, StringComparison.Ordinal); // loaded...
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(s), StringComparison.Ordinal); // ...but never serialised
        Assert.DoesNotContain(Secret, s.ToString(), StringComparison.Ordinal);
    }
}
