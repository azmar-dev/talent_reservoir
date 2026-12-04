using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// The two sandbox processes as real containers (Phase 4): clamd with the project's clamd.conf and the signatures
/// downloaded by the dev stack's freshclam (deploy/.data/clamav), and the extractor image built from extractor/
/// and run hardened like in compose (read-only root fs, no capabilities, no-new-privileges).
/// </summary>
public sealed class SandboxFixture : IAsyncLifetime
{
    public const string ExtractorImage = "talent-reservoir/extractor:integration-test";
    private const string ClamAvImage = "clamav/clamav:1.5.5@sha256:cc5dfc094ba3afcec914ce00a860e9263d24ac6625131fc69c943cdd2bae5f56";

    private IContainer? _clamd;
    private IContainer? _extractor;

    public Uri ClamdUri { get; private set; } = null!;
    public Uri ExtractorUri { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var root = PostgresFixture.RepoRoot();
        var signatures = Path.Combine(root, "deploy", ".data", "clamav");
        if (!File.Exists(Path.Combine(signatures, "main.cvd")) && !File.Exists(Path.Combine(signatures, "main.cld")))
            throw new InvalidOperationException(
                "ClamAV signatures are missing. Start the dev stack once (deploy/scripts/dev-up.sh) so freshclam downloads them to deploy/.data/clamav.");

        await BuildExtractorImageAsync(root);

        _clamd = new ContainerBuilder(ClamAvImage)
            .WithEntrypoint("/sbin/tini", "--", "clamd", "--foreground")
            .WithBindMount(signatures, "/var/lib/clamav", AccessMode.ReadOnly)
            .WithBindMount(Path.Combine(root, "deploy", "clamav", "clamd.conf"), "/etc/clamav/clamd.conf", AccessMode.ReadOnly)
            .WithPortBinding(3310, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("/usr/local/bin/clamdcheck.sh"))
            .Build();

        _extractor = Hardened(new ContainerBuilder(ExtractorImage))
            .WithPortBinding(8000, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8000).ForPath("/health")))
            .Build();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await Task.WhenAll(_clamd.StartAsync(cts.Token), _extractor.StartAsync(cts.Token));
        ClamdUri = new Uri($"tcp://{_clamd.Hostname}:{_clamd.GetMappedPublicPort(3310)}");
        ExtractorUri = new Uri($"http://{_extractor.Hostname}:{_extractor.GetMappedPublicPort(8000)}");
    }

    /// <summary>Compose's extractor hardening: read-only root fs with a tmpfs /tmp, no capabilities, no-new-privileges.</summary>
    public static ContainerBuilder Hardened(ContainerBuilder builder) => builder
        .WithCreateParameterModifier(p =>
        {
            var host = p.HostConfig!;
            host.ReadonlyRootfs = true;
            host.Init = true;
            host.CapDrop = ["ALL"];
            host.SecurityOpt = ["no-new-privileges:true"];
            host.Tmpfs = new Dictionary<string, string> { ["/tmp"] = "size=512m" };
            host.Memory = 1536L * 1024 * 1024;
            host.PidsLimit = 256;
        });

    /// <summary>An internal (no egress) network like compose's sandbox-extract.</summary>
    public static INetwork InternalNetwork() => new NetworkBuilder()
        .WithName("tr-sandbox-" + Guid.NewGuid().ToString("N")[..8])
        .WithCreateParameterModifier(p => p.Internal = true)
        .Build();

    private static async Task BuildExtractorImageAsync(string root)
    {
        var psi = new ProcessStartInfo("docker", ["build", "-q", "-t", ExtractorImage, Path.Combine(root, "extractor")])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("docker could not be started.");
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException("Building the extractor image failed: " + await stderr);
    }

    public async Task DisposeAsync()
    {
        if (_clamd is not null) await _clamd.DisposeAsync();
        if (_extractor is not null) await _extractor.DisposeAsync();
    }
}
