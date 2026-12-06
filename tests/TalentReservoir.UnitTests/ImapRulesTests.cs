using System.Net;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;

namespace TalentReservoir.UnitTests;

/// <summary>ADR 0022: which IMAP addresses the Worker may reach, and how positions and ids are kept.</summary>
public sealed class ImapRulesTests
{
    [Theory]
    [InlineData("93.184.215.14", true)]
    [InlineData("2a00:1450:4001:80b::200e", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.18.0.3", false)]      // Docker's networks
    [InlineData("192.168.50.10", false)]
    [InlineData("100.64.0.1", false)]       // shared address space
    [InlineData("169.254.169.254", false)]  // cloud metadata
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]  // IPv4-mapped private
    [InlineData("64:ff9b::a00:1", false)]   // NAT64 to private
    [InlineData("2002:a00:1::1", false)]    // 6to4
    [InlineData("2001:db8::1", false)]      // documentation
    [InlineData("2001:0:4136:e378::1", false)] // Teredo
    [InlineData("192.88.99.1", false)]      // 6to4 relay
    public void Only_globally_routable_addresses_are_public(string address, bool expected) =>
        Assert.Equal(expected, ImapEndpointGuard.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public void Listed_private_hosts_are_parsed_case_insensitively_with_their_ports()
    {
        var settings = ImapSettings.Parse(" Proton-Bridge:1143, mail.corp.internal ;192.168.50.10 [fd00::5]:1993 fd00::6 bad:port:x:1");
        Assert.True(settings.IsListed("proton-bridge", 1143));
        Assert.False(settings.IsListed("proton-bridge", 993));  // only its port
        Assert.False(settings.IsListed("proton-bridge", 5432));
        Assert.True(settings.IsListed("MAIL.corp.internal", 993)); // no port: the IMAP ports
        Assert.False(settings.IsListed("mail.corp.internal", 5432));
        Assert.True(settings.IsListed("192.168.50.10", 143));
        Assert.True(settings.IsListed("fd00::5", 1993));
        Assert.True(settings.IsListed("fd00::6", 993));
        Assert.False(settings.IsListed("postgres", 5432));
        Assert.Empty(ImapSettings.Parse(null).PrivateHosts);
    }

    [Fact]
    public void Message_ids_carry_the_server_folder_and_numbering()
    {
        Assert.Equal("0a1b2c3d:1700000000:42", ImapMailSource.MessageId("0a1b2c3d", 1700000000, 42));
        Assert.Equal(("0a1b2c3d", 1700000000u, 42u), ImapMailSource.ParseId("0a1b2c3d:1700000000:42"));
        Assert.Null(ImapMailSource.ParseId("1700000000:42"));
        Assert.Null(ImapMailSource.ParseId("0a1b2c3d:1:0"));
        Assert.Null(ImapMailSource.ParseId("0A1B2C3D:1:2"));
        Assert.Null(ImapMailSource.ParseId("0a1b2c3d:a:b"));
        Assert.Null(ImapMailSource.ParseId("0a1b2c3d:-1:5"));
    }

    [Fact]
    public void The_tag_names_server_user_and_folder_but_not_port()
    {
        static MailSourceConfig Config(string host, int port, string user, string folder) =>
            new(Guid.Empty, MailSourceKind.Imap, "a@example.test", folder, new MailCredentials(), new ImapServer(host, port, ImapSecurity.Tls, user, null));
        var tag = ImapMailSource.Tag(Config("imap.example.com", 993, "a@example.test", "INBOX"));
        Assert.Matches("^[0-9a-f]{8}$", tag);
        Assert.Equal(tag, ImapMailSource.Tag(Config("IMAP.example.com", 143, "A@example.test", "INBOX")));
        Assert.NotEqual(tag, ImapMailSource.Tag(Config("imap.example.org", 993, "a@example.test", "INBOX")));
        Assert.NotEqual(tag, ImapMailSource.Tag(Config("imap.example.com", 993, "b@example.test", "INBOX")));
        Assert.NotEqual(tag, ImapMailSource.Tag(Config("imap.example.com", 993, "a@example.test", "CVs")));
    }

    [Fact]
    public void The_sync_position_survives_a_round_trip_and_bad_state_starts_over()
    {
        var state = new ImapSyncState(1700000000, 512, DateTimeOffset.UnixEpoch, null);
        Assert.Equal(state, ImapSyncState.Parse(state.ToJson()));
        Assert.Equal(new ImapSyncState(0, 0), ImapSyncState.Parse("{not json"));
        Assert.Equal(new ImapSyncState(0, 0), ImapSyncState.Parse(null));
    }

    [Fact]
    public void Fingerprints_are_shown_in_pairs()
        => Assert.Equal("AB:CD:EF", ImapMailSource.Format("ABCDEF"));
}
