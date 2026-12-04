using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace TalentReservoir.IntegrationTests;

/// <summary>A real Meilisearch (the compose image) with a master key, for the search tests (doc 05 §8).</summary>
public sealed class MeiliFixture : IAsyncLifetime
{
    private const string Image = "getmeili/meilisearch:v1.59.0@sha256:159db8c7967f7443f7f4b73fe0382e31cbdc27727641d9867d246c71685ad0e5";
    public const string MasterKey = "test-master-key-0123456789abcdef";

    private IContainer? _container;
    public Uri Url { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _container = new ContainerBuilder(Image)
            .WithEnvironment("MEILI_MASTER_KEY", MasterKey)
            .WithEnvironment("MEILI_ENV", "production")
            .WithEnvironment("MEILI_NO_ANALYTICS", "true")
            .WithPortBinding(7700, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(7700).ForPath("/health")))
            .Build();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await _container.StartAsync(cts.Token);
        Url = new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(7700)}");
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}
