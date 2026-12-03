using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentReservoir.Infrastructure;

namespace TalentReservoir.UnitTests;

/// <summary>Security review M6: no ephemeral or unencrypted key ring outside Development.</summary>
public class DataProtectionSetupTests
{
    private static void Register(string environment, Dictionary<string, string?> extra)
    {
        var values = new Dictionary<string, string?> { ["TALENT_RESERVOIR_DB_APP"] = "Host=db;Username=app" };
        foreach (var (k, v) in extra) values[k] = v;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        new ServiceCollection().AddTalentReservoirInfrastructure(config, new Env(environment));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Outside_development_keys_path_and_cert_are_required(string env)
    {
        Assert.Throws<InvalidOperationException>(() => Register(env, []));
        Assert.Throws<InvalidOperationException>(() => Register(env, new() { ["TALENT_RESERVOIR_DP_KEYS_PATH"] = "/tmp/k" }));
    }

    [Fact]
    public void A_configured_but_missing_cert_fails_even_in_development()
    {
        Assert.Throws<InvalidOperationException>(() => Register("Development", new()
        {
            ["TALENT_RESERVOIR_DP_KEYS_PATH"] = "/tmp/k",
            ["TALENT_RESERVOIR_DP_CERT_PATH"] = "/nonexistent/dp-cert.pfx",
        }));
    }

    [Fact]
    public void Development_may_run_without_a_key_ring() => Register("Development", []);

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
