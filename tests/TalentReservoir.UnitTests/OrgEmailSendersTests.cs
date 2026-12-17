using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Messaging;

namespace TalentReservoir.UnitTests;

public sealed class OrgEmailSendersTests
{
    [Fact]
    public async Task The_servers_off_switch_wins_over_every_orgs_settings()
    {
        // Review M1: a restored database's settings (e.g. SMTP without login) must not send from a restore test.
        var settings = TalentReservoirSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TALENT_RESERVOIR_DB_APP"] = "Host=db;Username=app",
            ["TALENT_RESERVOIR_EMAIL_SENDING"] = "off",
        }).Build());
        Assert.True(settings.EmailSendingDisabled);
        var senders = new OrgEmailSenders(null!, new SmtpEmailSender(new SmtpSettings("mailpit", 1025, "None", null, null, "a@example.test")),
            null!, null!, TimeProvider.System, settings, null!);
        Assert.Equal("none", (await senders.ForOrgAsync(Guid.NewGuid(), default)).Transport);
        Assert.Equal("none", (await senders.ForOrgAsync(null, default)).Transport);
    }

    [Fact]
    public void A_leftover_graph_transport_in_env_never_stops_the_worker()
    {
        // Before ADR 0029 Microsoft 365 was set in .env. A stale line must not stop all email: it is ignored with a warning.
        var settings = TalentReservoirSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TALENT_RESERVOIR_DB_APP"] = "Host=db;Username=app",
            ["TALENT_RESERVOIR_EMAIL_TRANSPORT"] = "graph",
        }).Build());
        var services = new ServiceCollection();
        services.AddEmailSending(settings, new Env("Production"));
        Assert.Contains(services, d => d.ServiceType == typeof(IEmailSender) && d.ImplementationType == typeof(DisabledEmailSender));
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Name == "LegacyGraphTransportWarning");
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
