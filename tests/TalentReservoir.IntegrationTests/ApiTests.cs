using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using TalentReservoir.Application.Health;

namespace TalentReservoir.IntegrationTests;

[Collection(PostgresGroup.Name)]
public sealed class ApiTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly string _dpDir = Directory.CreateTempSubdirectory("tr-dp-").FullName;

    public ApiTests(PostgresFixture pg)
    {
        // Settings are read while the host is built, so they are passed as environment variables.
        // Meili/S3 point at closed ports: those checks must report Unhealthy, not crash.
        Environment.SetEnvironmentVariable("TALENT_RESERVOIR_DB_APP", pg.AppConnectionString);
        Environment.SetEnvironmentVariable("TALENT_RESERVOIR_MEILI_URL", "http://127.0.0.1:9");
        Environment.SetEnvironmentVariable("TALENT_RESERVOIR_S3_ENDPOINT", "http://127.0.0.1:9");
        // Outside Development a persisted, certificate-protected key ring is mandatory (M6): give it one.
        var certPath = Path.Combine(_dpDir, "dp-cert.pfx");
        using (var rsa = RSA.Create(2048))
        {
            var req = new CertificateRequest("CN=test-data-protection", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllBytes(certPath, cert.Export(X509ContentType.Pfx, "test"));
        }
        Environment.SetEnvironmentVariable("TALENT_RESERVOIR_DP_KEYS_PATH", Path.Combine(_dpDir, "keys"));
        Environment.SetEnvironmentVariable("TALENT_RESERVOIR_DP_CERT_PATH", certPath);
        // Outside Development secrets are accepted only as files (review L5).
        var pwFile = Path.Combine(_dpDir, "dp-cert-password");
        File.WriteAllText(pwFile, "test");
        Environment.SetEnvironmentVariable("TALENT_RESERVOIR_DP_CERT_PASSWORD", null);
        Environment.SetEnvironmentVariable("TALENT_RESERVOIR_DP_CERT_PASSWORD_FILE", pwFile);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Testing"));
        _client = _factory.CreateClient();
    }

    [Fact]
    public async Task Live_is_up_without_dependencies()
    {
        var resp = await _client.GetAsync(new Uri("/health/live", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Ready_reports_every_dependency_and_503_when_any_is_down()
    {
        var resp = await _client.GetAsync(new Uri("/health/ready", UriKind.Relative));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);

        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var deps = body.GetProperty("dependencies").EnumerateArray()
            .ToDictionary(d => d.GetProperty("name").GetString()!, d => d.GetProperty("status").GetString()!);

        string[] expected = [DependencyNames.Postgres, DependencyNames.Meilisearch, DependencyNames.ObjectStorage, .. DependencyNames.WorkerReported];
        Assert.Equal(expected.Order(), deps.Keys.Order());
        Assert.Equal("Healthy", deps[DependencyNames.Postgres]);
        Assert.Equal("Unhealthy", deps[DependencyNames.Meilisearch]);
        Assert.Equal("Unhealthy", deps[DependencyNames.ObjectStorage]);
    }

    [Fact]
    public async Task Ready_never_leaks_exception_details()
    {
        var resp = await _client.GetAsync(new Uri("/health/ready", UriKind.Relative));
        var text = await resp.Content.ReadAsStringAsync();
        Assert.Contains("dependencies", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task System_info_returns_product_name()
    {
        var info = await _client.GetFromJsonAsync<JsonElement>(new Uri("/api/system/info", UriKind.Relative));
        Assert.Equal(TalentReservoir.Domain.ProductInfo.Name, info.GetProperty("product").GetString());
    }

    [Fact]
    public async Task Unknown_api_route_is_404_not_the_spa()
    {
        var resp = await _client.GetAsync(new Uri("/api/does-not-exist", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Client_routes_fall_back_to_the_spa()
    {
        var resp = await _client.GetAsync(new Uri("/candidates/123", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/html", resp.Content.Headers.ContentType?.MediaType);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        Directory.Delete(_dpDir, recursive: true);
    }
}
