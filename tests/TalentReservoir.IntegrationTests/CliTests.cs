using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Hosting;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;

namespace TalentReservoir.IntegrationTests;

[Collection(PostgresGroup.Name)]
public sealed class CliTests(PostgresFixture pg) : IDisposable
{
    private readonly TestApi _api = new(pg); // sets the TALENT_RESERVOIR_* environment the CLI reads

    private static async Task<(int Code, string Out, string Err)> RunAsync(params string[] args)
    {
        var (oldOut, oldErr) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try { return (await Cli.RunAsync(args), stdout.ToString(), stderr.ToString()); }
        finally { Console.SetOut(oldOut); Console.SetError(oldErr); }
    }

    [Fact]
    public async Task Init_org_then_create_admin_prints_a_working_invite_link()
    {
        var slug = "cli-" + Guid.NewGuid().ToString("N")[..8];
        var (code, output, err) = await RunAsync("init-org", "--name", "Cli Test Org", "--slug", slug, "--time-zone", "Asia/Baghdad", "--phone-region", "iq");
        Assert.True(code == 0, err);
        Assert.Contains(slug, output, StringComparison.Ordinal);

        await using (var db = PostgresFixture.CreateContext(pg.AppConnectionString))
        {
            var org = await db.Organizations.SingleAsync(o => o.Slug == slug);
            var settings = OrgSettings.FromJson(org.SettingsJson);
            Assert.Equal("Asia/Baghdad", settings.DefaultTimeZone);
            Assert.Equal("IQ", settings.DefaultPhoneRegion);
            Assert.Equal("Cli Test Org", settings.Branding.DisplayName);
        }

        Assert.Equal(1, (await RunAsync("init-org", "--name", "Again", "--slug", slug, "--time-zone", "UTC")).Code); // not twice

        var email = $"admin-{Guid.NewGuid():N}@example.test";
        (code, output, err) = await RunAsync("create-admin", "--org", slug, "--email", email);
        Assert.True(code == 0, err);
        var link = output.Split('\n').Select(l => l.Trim()).Single(l => l.StartsWith("https://talent.test/accept-invite#token=", StringComparison.Ordinal));

        using var client = _api.Client();
        var accept = await client.PostAsync("/api/auth/invites/accept", new { token = TestApi.Fragment(link)["token"], password = TestApi.Password });
        await TestClient.EnsureAsync(accept, System.Net.HttpStatusCode.OK);
        Assert.Equal(Roles.Admin, (await client.GetJsonAsync("/api/auth/me")).GetProperty("role").GetString());
    }

    [Fact]
    public async Task Bad_arguments_fail_with_a_message()
    {
        Assert.Equal(1, (await RunAsync("init-org", "--name", "X", "--slug", "Bad Slug!", "--time-zone", "UTC")).Code);
        Assert.Equal(1, (await RunAsync("init-org", "--name", "X", "--slug", "okslug", "--time-zone", "Mars/Olympus")).Code);
        Assert.Equal(1, (await RunAsync("create-admin", "--org", "no-such-org", "--email", "a@example.test")).Code);
        Assert.Equal(2, (await RunAsync("init-org", "--name")).Code);
    }

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Seed_demo_runs_only_in_development_and_its_services_resolve()
    {
        var (code, _, err) = await RunAsync("seed-demo", "--org", "nope");
        Assert.Equal(1, code);
        Assert.Contains("Development", err, StringComparison.Ordinal);

        // In Development the host validates every registration on build, so a missing dependency fails here.
        var (oldOut, oldErr) = (Console.Out, Console.Error);
        using var stderr = new StringWriter();
        Console.SetError(stderr);
        try
        {
            Assert.Equal(1, await Cli.RunAsync(["seed-demo", "--org", "no-such-org"], environment: "Development"));
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldErr); }
        Assert.Contains("No organization with slug 'no-such-org'", stderr.ToString(), StringComparison.Ordinal);
    }
}
