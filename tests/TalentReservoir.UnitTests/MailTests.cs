using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Infrastructure.Mail;

namespace TalentReservoir.UnitTests;

public sealed class MailSourceRuleTests
{
    private static readonly DateTimeOffset Cut = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(MailSourceMode.Both, -1, true, true)]
    [InlineData(MailSourceMode.Both, 1, true, false)]
    [InlineData(MailSourceMode.Live, -1, false, true)]
    [InlineData(MailSourceMode.Live, 1, true, false)]
    [InlineData(MailSourceMode.Backfill, -1, true, true)]
    [InlineData(MailSourceMode.Backfill, 1, false, false)]
    public void Modes_split_live_and_backlog(MailSourceMode mode, int days, bool keep, bool backlog) =>
        Assert.Equal((keep, backlog), MailSource.Classify(mode, Cut, Cut.AddDays(days)));

    [Fact]
    public void Without_a_cut_off_nothing_is_backlog() => Assert.Equal((true, false), MailSource.Classify(MailSourceMode.Live, null, Cut));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 8)]
    [InlineData(6, 30)]
    [InlineData(50, 30)]
    public void Failures_back_off_up_to_30_minutes(int failures, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), MailSource.RetryDelay(failures, TimeSpan.FromMinutes(1)));

    private sealed record A(string Type, bool Inline);

    [Fact]
    public void Inline_images_are_skipped_unless_they_are_all_there_is()
    {
        A[] mixed = [new("application/pdf", false), new("image/png", true)];
        Assert.Equal([mixed[0]], AttachmentSelection.Select(mixed, a => a.Inline, a => a.Type));
        A[] onlyInline = [new("image/jpeg", true), new("image/gif", true)];
        Assert.Equal([onlyInline[0]], AttachmentSelection.Select(onlyInline, a => a.Inline, a => a.Type));
    }
}

public sealed class GraphRuleTests
{
    private static readonly GraphApiSettings Settings = GraphApiSettings.Default;

    [Theory]
    [InlineData("https://graph.microsoft.com/v1.0/users/x/mailFolders/inbox/messages/delta?$deltatoken=a", true)]
    [InlineData("https://GRAPH.microsoft.com/v1.0/users/x", true)]
    [InlineData("https://graph.microsoft.com/beta/users/x", false)]
    [InlineData("http://graph.microsoft.com/v1.0/users/x", false)]
    [InlineData("https://graph.microsoft.com.attacker.test/v1.0/users/x", false)]
    [InlineData("https://graph.microsoft.com:8443/v1.0/users/x", false)]
    [InlineData("https://user@attacker.test/v1.0/", false)]
    public void Only_links_on_the_configured_graph_api_are_followed(string link, bool ok) =>
        Assert.Equal(ok, Settings.IsGraphUrl(new Uri(link)));

    [Fact]
    public void Scope_is_the_graph_host_default() => Assert.Equal("https://graph.microsoft.com/.default", Settings.Scope);

    [Fact]
    public void Nested_attachment_ids_round_trip_and_bad_ids_are_refused()
    {
        Assert.Equal(["a", "b"], AttachmentPath.Decode(AttachmentPath.Encode(["a", "b"])));
        Assert.Throws<MailSourceException>(() => AttachmentPath.Decode("a||b"));
        Assert.Throws<MailSourceException>(() => AttachmentPath.Decode("a|b|c|d"));
    }

    [Fact]
    public void Sync_state_survives_garbage() => Assert.Null(GraphSyncState.Parse("{not json").DeltaLink);

    [Fact]
    public void Configs_and_credentials_never_print_secrets()
    {
        var credentials = new MailCredentials { TenantId = "t", ClientId = "c", ClientSecret = "s3cret" };
        Assert.DoesNotContain("s3cret", credentials.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", new MailSourceConfig(Guid.Empty, MailSourceKind.Graph, "a@b.test", "Inbox", credentials).ToString(), StringComparison.Ordinal);
    }
}

public sealed class MailTextTests
{
    private static readonly string[] Roles = ["Mail.ReadWrite", "User.Read.All"];

    [Fact]
    public void Cuts_at_whole_characters_and_replaces_lone_surrogates()
    {
        Assert.Equal("ab", MailText.Clean("ab😀", 3));
        Assert.Equal("ab😀", MailText.Clean("ab😀", 4));
        Assert.Equal("a�b", MailText.Clean("a\uD83Db", 10));
    }

    [Fact]
    public void Removes_controls_and_bidi_marks_but_keeps_joiners()
    {
        Assert.Equal("Invoice fdp.exe", MailText.Clean("Invoice ‮fdp.exe\u0000", 100));
        Assert.Equal("می‌خواهم", MailText.Clean("می‌خواهم​", 100));
        Assert.Null(MailText.Clean(" ‎ ", 100));
    }

    [Fact]
    public void Tenant_wide_mail_roles_are_read_from_the_token()
    {
        static string Token(object payload) => "h." + Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".s";
        Assert.Equal(["Mail.ReadWrite"], GraphTokenProvider.TenantWideMailRoles(Token(new { roles = Roles })));
        Assert.Empty(GraphTokenProvider.TenantWideMailRoles(Token(new { aud = "x" })));
        Assert.Empty(GraphTokenProvider.TenantWideMailRoles("not-a-jwt"));
    }
}
