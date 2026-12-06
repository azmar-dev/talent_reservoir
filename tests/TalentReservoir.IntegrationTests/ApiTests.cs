using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TalentReservoir.Application.Health;
using TalentReservoir.Domain.Security;

namespace TalentReservoir.IntegrationTests;

[Collection(PostgresGroup.Name)]
public sealed class ApiTests(PostgresFixture pg) : IDisposable
{
    private readonly TestApi _api = new(pg);

    [Fact]
    public async Task Live_is_up_without_dependencies()
    {
        using var client = _api.Client();
        var resp = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Ready_is_503_when_a_dependency_is_down_and_hides_details_from_anonymous_callers()
    {
        using var client = _api.Client();
        var resp = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Unhealthy", body.GetProperty("status").GetString());
        Assert.True(!body.TryGetProperty("dependencies", out var deps) || deps.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Ready_reports_every_dependency_to_an_admin_without_leaking_exceptions()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var resp = await admin.Client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);

        var text = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Exception", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", text, StringComparison.OrdinalIgnoreCase);

        var deps = JsonDocument.Parse(text).RootElement.GetProperty("dependencies").EnumerateArray()
            .ToDictionary(d => d.GetProperty("name").GetString()!, d => d.GetProperty("status").GetString()!);
        string[] expected = [DependencyNames.Postgres, DependencyNames.Meilisearch, DependencyNames.ObjectStorage, .. DependencyNames.WorkerReported];
        Assert.Equal(expected.Order(), deps.Keys.Order());
        Assert.Equal("Healthy", deps[DependencyNames.Postgres]);
        Assert.Equal("Unhealthy", deps[DependencyNames.Meilisearch]);
        Assert.Equal("Unhealthy", deps[DependencyNames.ObjectStorage]);
    }

    [Fact]
    public async Task System_info_returns_product_name_license_and_source()
    {
        using var client = _api.Client();
        var info = await client.GetJsonAsync("/api/system/info");
        Assert.Equal(TalentReservoir.Domain.ProductInfo.Name, info.GetProperty("product").GetString());
        // AGPL-3.0 §13 (ADR 0023): every user, signed in or not, is offered the source.
        Assert.Equal("AGPL-3.0-or-later", info.GetProperty("license").GetString());
        Assert.StartsWith("https://", info.GetProperty("sourceUrl").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_api_route_is_404_not_the_spa()
    {
        using var client = _api.Client();
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var resp = await user.Client.GetAsync("/api/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Client_routes_fall_back_to_the_spa()
    {
        using var client = _api.Client();
        var resp = await client.GetAsync("/candidates/123");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/html", resp.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Security_headers_are_set()
    {
        using var client = _api.Client();
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/system/info", UriKind.Relative));
        req.Headers.Host = "talent.test"; // HSTS is never sent for localhost
        var resp = await client.Http.SendAsync(req);
        var csp = resp.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("object-src 'none'", csp, StringComparison.Ordinal);
        Assert.Equal("nosniff", resp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", resp.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("max-age=", resp.Headers.GetValues("Strict-Transport-Security").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Clients_outside_the_allowed_networks_are_refused()
    {
        using var outside = _api.Client("192.0.2.10");
        Assert.Equal(HttpStatusCode.Forbidden, (await outside.Http.GetAsync(new Uri("/api/system/info", UriKind.Relative))).StatusCode);
        using var loopback = _api.Client("127.0.0.1");
        Assert.Equal(HttpStatusCode.OK, (await loopback.Http.GetAsync(new Uri("/health/live", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task Unknown_host_headers_are_refused()
    {
        using var client = _api.Client();
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/system/info", UriKind.Relative));
        req.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.Http.SendAsync(req)).StatusCode);
    }

    public void Dispose() => _api.Dispose();
}
