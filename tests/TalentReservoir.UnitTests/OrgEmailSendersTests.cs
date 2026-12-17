using Microsoft.Extensions.Configuration;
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
}
