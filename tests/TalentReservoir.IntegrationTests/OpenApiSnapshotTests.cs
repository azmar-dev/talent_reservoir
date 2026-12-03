using System.Net;
using System.Text.Json;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Keeps web/src/api/openapi.json (the source of the generated TypeScript client) in step with the API.
/// Locally the file is rewritten; in CI (CI=true) a difference fails the build.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class OpenApiSnapshotTests(PostgresFixture pg) : IDisposable
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly TestApi _api = new(pg);

    [Fact]
    public async Task Openapi_snapshot_is_current()
    {
        using var client = _api.Client();
        var resp = await client.GetAsync("/openapi/v1.json");
        await TestClient.EnsureAsync(resp, HttpStatusCode.OK);
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("paths").TryGetProperty("/api/auth/login", out _));
        // Servers depend on the test host; drop them so the snapshot is stable.
        var json = JsonSerializer.Serialize(
            doc.RootElement.EnumerateObject().Where(p => p.Name != "servers").ToDictionary(p => p.Name, p => p.Value),
            Indented) + "\n";

        var path = Path.Combine(PostgresFixture.RepoRoot(), "web", "src", "api", "openapi.json");
        var existing = File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
        if (existing == json) return;
        if (Environment.GetEnvironmentVariable("CI") == "true")
            Assert.Fail("web/src/api/openapi.json is out of date: run the integration tests locally and commit the result, then pnpm gen:api.");
        await File.WriteAllTextAsync(path, json);
    }

    public void Dispose() => _api.Dispose();
}
