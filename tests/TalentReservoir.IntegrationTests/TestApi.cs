using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// The API on a TestServer against the shared Postgres container, configured like production
/// ("Testing" environment: strict secrets, __Host- cookies over https). Each client gets its own
/// client IP (X-Test-Ip, applied before any app middleware) so per-IP rate limits do not collide.
/// </summary>
public sealed class TestApi : IDisposable
{
    public const string Password = "Sunlit-Harbor-Quietly-47";
    public const string AllowedNetwork = "10.0.0.0/8";
    private static int _ipCounter;

    private readonly string _tempDir = Directory.CreateTempSubdirectory("tr-test-").FullName;
    public WebApplicationFactory<Program> Factory { get; }

    /// <summary>The Worker's erasure journal for this test (doc 06 §8).</summary>
    public string JournalPath => Path.Combine(_tempDir, "journal", "erasures.jsonl");

    public TestApi(PostgresFixture pg, string environment = "Testing", Action<IServiceCollection>? services = null, string? publicOrg = null,
        MeiliFixture? meili = null, string? imapPrivateHosts = null, string? llmPrivateHosts = null)
    {
        Set("IMAP_PRIVATE_HOSTS", imapPrivateHosts);
        Set("LLM_PRIVATE_HOSTS", llmPrivateHosts);
        // Settings are read while the host is built, so they are passed as environment variables.
        // Meili/S3 point at closed ports: those checks must report Unhealthy, not crash.
        Set("DB_APP", pg.AppConnectionString);
        Set("MEILI_URL", meili?.Url.ToString() ?? "http://127.0.0.1:9");
        Set("MEILI_KEY", null);
        Set("MEILI_KEY_FILE", null);
        if (meili is not null)
        {
            var keyFile = Path.Combine(_tempDir, "meili-key");
            File.WriteAllText(keyFile, MeiliFixture.MasterKey);
            Set("MEILI_KEY_FILE", keyFile);
        }
        Set("S3_ENDPOINT", "http://127.0.0.1:9");
        Set("PUBLIC_URL", "https://talent.test/");
        Set("ALLOWED_NETWORKS", AllowedNetwork);
        Set("EMAIL_TRANSPORT", "none");
        Set("PUBLIC_ORG", publicOrg);
        Set("ERASURE_JOURNAL", JournalPath);
        // Outside Development a persisted, certificate-protected key ring is mandatory, and secrets come from files.
        var certPath = Path.Combine(_tempDir, "dp-cert.pfx");
        using (var rsa = RSA.Create(2048))
        {
            var req = new CertificateRequest("CN=test-data-protection", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllBytes(certPath, cert.Export(X509ContentType.Pfx, "test"));
        }
        var pwFile = Path.Combine(_tempDir, "dp-cert-password");
        File.WriteAllText(pwFile, "test");
        Set("DP_KEYS_PATH", Path.Combine(_tempDir, "keys"));
        Set("DP_CERT_PATH", certPath);
        Set("DP_CERT_PASSWORD", null);
        Set("DP_CERT_PASSWORD_FILE", pwFile);
        var pepperFile = Path.Combine(_tempDir, "recovery-pepper");
        File.WriteAllText(pepperFile, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        Set("RECOVERY_PEPPER", null);
        Set("RECOVERY_PEPPER_FILE", pepperFile);

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(environment);
            b.ConfigureServices(s => s.AddTransient<IStartupFilter, TestIpStartupFilter>());
            if (services is not null) b.ConfigureTestServices(services);
        });
    }

    private static void Set(string key, string? value) => Environment.SetEnvironmentVariable("TALENT_RESERVOIR_" + key, value);

    public static string NextIp()
    {
        var n = Interlocked.Increment(ref _ipCounter);
        return $"10.77.{n / 250 % 250}.{n % 250 + 1}";
    }

    public TestClient Client(string? ip = null)
    {
        var http = Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
            AllowAutoRedirect = false,
        });
        http.DefaultRequestHeaders.Add(TestIpStartupFilter.Header, ip ?? NextIp());
        return new TestClient(http);
    }

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public Task<Guid> CreateOrgAsync(string? name = null) => InScopeAsync(async sp =>
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var id = Guid.CreateVersion7();
        var displayName = name ?? "Test Org " + id.ToString("N")[..6];
        db.Organizations.Add(new Organization
        {
            Id = id,
            Name = displayName,
            Slug = "t-" + id.ToString("N")[..12],
            SettingsJson = new OrgSettings { Branding = new BrandingSettings { DisplayName = displayName } }.ToJson(),
        });
        await db.SaveChangesAsync();
        return id;
    });

    /// <summary>Creates an invite directly (as create-admin does) and returns its raw token.</summary>
    public Task<string> InviteAsync(Guid orgId, string email, string role) => InScopeAsync(async sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(orgId);
        var result = await sp.GetRequiredService<InviteService>().CreateAsync(email, role, "Test " + role, CancellationToken.None, sendEmail: false);
        Assert.Null(result.Error);
        return Fragment(result.Link!)["token"];
    });

    public Task<SystemEmail?> LatestEmailAsync(string to, string kind) => InScopeAsync(sp =>
        sp.GetRequiredService<AppDbContext>().SystemEmails.AsNoTracking()
            .Where(e => e.ToAddress == to && e.Kind == kind).OrderByDescending(e => e.CreatedAt).FirstOrDefaultAsync());

    /// <summary>The link inside an email's text body, with its fragment parsed.</summary>
    public static Dictionary<string, string> LinkFragment(SystemEmail email)
    {
        var link = email.TextBody!.Split('\n').Single(l => l.StartsWith("https://", StringComparison.Ordinal));
        return Fragment(link);
    }

    public static Dictionary<string, string> Fragment(string link) =>
        new Uri(link).Fragment.TrimStart('#').Split('&')
            .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

    public static string CurrentCode(string secret) =>
        Totp.Compute(Base32.Decode(secret.Replace(" ", "", StringComparison.Ordinal)), Totp.CounterAt(DateTimeOffset.UtcNow));

    /// <summary>A code from a different 30 s window than <see cref="CurrentCode"/>'s ±1 tolerance.</summary>
    public static string WrongCode(string secret) =>
        Totp.Compute(Base32.Decode(secret.Replace(" ", "", StringComparison.Ordinal)), Totp.CounterAt(DateTimeOffset.UtcNow) + 10);

    /// <summary>Invite → accept → enrol. Returns a signed-in, enrolled client.</summary>
    public async Task<SignedInUser> CreateUserAsync(Guid orgId, string role, string? email = null)
    {
        email ??= $"u-{Guid.NewGuid():N}@example.test";
        var token = await InviteAsync(orgId, email, role);
        var client = Client();
        var accept = await client.PostAsync("/api/auth/invites/accept", new { token, password = Password });
        await TestClient.EnsureAsync(accept, HttpStatusCode.OK);
        var setup = await client.PostJsonAsync("/api/auth/enrol/start");
        var secret = setup.GetProperty("secret").GetString()!;
        var confirm = await client.PostAsync("/api/auth/enrol/confirm", new { code = CurrentCode(secret) });
        await TestClient.EnsureAsync(confirm, HttpStatusCode.OK);
        var codes = (await confirm.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCodes")
            .EnumerateArray().Select(c => c.GetString()!).ToList();
        var userId = (await client.GetJsonAsync("/api/auth/me")).GetProperty("id").GetGuid();
        return new SignedInUser(client, userId, email, secret, codes);
    }

    /// <summary>Signs in from a fresh client (another "device").</summary>
    public async Task<TestClient> SignInAsync(string email, string secret, string password = Password)
    {
        var client = Client();
        var login = await client.PostAsync("/api/auth/login", new { email, password });
        await TestClient.EnsureAsync(login, HttpStatusCode.OK);
        Assert.Equal("TwoFactorRequired", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        var second = await client.PostAsync("/api/auth/login/2fa", new { code = CurrentCode(secret) });
        await TestClient.EnsureAsync(second, HttpStatusCode.OK);
        return client;
    }

    public void Dispose()
    {
        Factory.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }
}

public sealed record SignedInUser(TestClient Client, Guid Id, string Email, string Secret, IReadOnlyList<string> RecoveryCodes);

/// <summary>HTTP helper that always sends a fresh antiforgery token on state-changing requests.</summary>
public sealed class TestClient(HttpClient http) : IDisposable
{
    public HttpClient Http { get; } = http;

    public async Task<string> AntiforgeryTokenAsync()
    {
        var json = await Http.GetFromJsonAsync<JsonElement>(new Uri("/api/antiforgery", UriKind.Relative));
        return json.GetProperty("token").GetString()!;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, bool antiforgery = true)
    {
        using var req = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null) req.Content = JsonContent.Create(body);
        if (antiforgery && method != HttpMethod.Get)
            req.Headers.Add("X-XSRF-TOKEN", await AntiforgeryTokenAsync());
        return await Http.SendAsync(req);
    }

    public Task<HttpResponseMessage> GetAsync(string path) => SendAsync(HttpMethod.Get, path);
    public Task<HttpResponseMessage> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body ?? new { });
    public Task<HttpResponseMessage> PutAsync(string path, object body) => SendAsync(HttpMethod.Put, path, body);
    public Task<HttpResponseMessage> DeleteAsync(string path) => SendAsync(HttpMethod.Delete, path);

    public async Task<JsonElement> GetJsonAsync(string path)
    {
        var resp = await GetAsync(path);
        await EnsureAsync(resp, HttpStatusCode.OK);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task<JsonElement> PostJsonAsync(string path, object? body = null)
    {
        var resp = await PostAsync(path, body);
        await EnsureAsync(resp, HttpStatusCode.OK);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    public static async Task EnsureAsync(HttpResponseMessage resp, HttpStatusCode expected)
    {
        if (resp.StatusCode != expected)
            Assert.Fail($"{resp.RequestMessage?.Method} {resp.RequestMessage?.RequestUri?.AbsolutePath}: expected {(int)expected}, got {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}");
    }

    public static async Task<string?> ProblemCodeAsync(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return json.TryGetProperty("code", out var c) ? c.GetString() : null;
    }

    public void Dispose() => Http.Dispose();
}

/// <summary>Sets the client IP from a header, before the app's own middleware (tests only).</summary>
public sealed class TestIpStartupFilter : IStartupFilter
{
    public const string Header = "X-Test-Ip";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((ctx, nextMw) =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(ctx.Request.Headers[Header].FirstOrDefault() ?? "10.0.0.1");
            return nextMw(ctx);
        });
        next(app);
    };
}
