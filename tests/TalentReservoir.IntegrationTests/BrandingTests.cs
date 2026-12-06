using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Media;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// ADR 0007: branding settings and images. Object storage, ClamAV and the extractor are replaced by
/// in-memory fakes here; the extractor's own image handling is tested in extractor/tests.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class BrandingTests : IDisposable
{
    private static readonly string[] En = ["en"];
    private static readonly byte[] FakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private readonly MemoryObjectStore _store = new();
    private readonly FakeScanner _scanner = new();
    private readonly FakeNormalizer _normalizer = new();
    private readonly TestApi _api;

    private readonly PostgresFixture _pg;

    public BrandingTests(PostgresFixture pg) => (_pg, _api) = (pg, new TestApi(pg, services: s =>
    {
        s.RemoveAll<IObjectStore>();
        s.AddSingleton<IObjectStore>(_store);
        s.AddSingleton<IVirusScanner>(_scanner);
        s.AddSingleton<IImageNormalizer>(_normalizer);
        s.AddScoped<MediaAssetProcessor>();
        s.AddScoped<MediaAssetHandler>();
    }));

    [Fact]
    public async Task Theme_settings_are_validated_and_served_to_signed_in_users()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var bad = await admin.Client.PutAsync("/api/admin/organization", new
        {
            name = "Org",
            settings = new { branding = new { displayName = "Org", headingFont = "Comic Sans; } body { display:none", primaryColor = "red" }, jobCodePrefix = "JOB", defaultTimeZone = "UTC", uiLanguages = En, cvLanguages = En },
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var ok = await admin.Client.PutAsync("/api/admin/organization", new
        {
            name = "Org",
            settings = new
            {
                branding = new
                {
                    displayName = "Example Branded",
                    primaryColor = "#123456", accentColor = "#FFAA00", darkSurfaceColor = "#101820", mutedColor = "#667788",
                    headingFont = "jetbrains-mono", bodyFont = "vazirmatn", cornerStyle = "square", headerStyle = "brand", defaultMode = "dark",
                },
                jobCodePrefix = "JOB", defaultTimeZone = "UTC", uiLanguages = En, cvLanguages = En,
            },
        });
        await TestClient.EnsureAsync(ok, HttpStatusCode.NoContent);

        var branding = await admin.Client.GetJsonAsync("/api/branding");
        Assert.Equal("Example Branded", branding.GetProperty("displayName").GetString());
        Assert.Equal("#123456", branding.GetProperty("primaryColor").GetString());
        Assert.Equal("jetbrains-mono", branding.GetProperty("headingFont").GetString());
        Assert.Equal("dark", branding.GetProperty("defaultMode").GetString());
    }

    [Fact]
    public async Task Anonymous_callers_get_the_neutral_theme_when_several_orgs_exist()
    {
        await _api.CreateOrgAsync();
        await _api.CreateOrgAsync();
        using var anon = _api.Client();
        var branding = await anon.GetJsonAsync("/api/branding");
        Assert.Equal(JsonValueKind.Null, branding.GetProperty("displayName").ValueKind);
        Assert.Equal("system", branding.GetProperty("bodyFont").GetString());
    }

    [Fact]
    public async Task The_configured_public_org_brands_the_sign_in_page_when_several_orgs_exist()
    {
        var name = "Public Org " + Guid.NewGuid().ToString("N")[..6];
        var org = await _api.CreateOrgAsync(name);
        await _api.CreateOrgAsync();
        var slug = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().Organizations.Where(o => o.Id == org).Select(o => o.Slug).SingleAsync());

        // Several orgs and no setting: neutral. With the setting: that org's branding.
        using (var plain = _api.Client())
            Assert.Equal(JsonValueKind.Null, (await plain.GetJsonAsync("/api/branding")).GetProperty("displayName").ValueKind);
        using var api = new TestApi(_pg, publicOrg: slug);
        using var anon = api.Client();
        Assert.Equal(name, (await anon.GetJsonAsync("/api/branding")).GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task An_upload_is_scanned_normalized_and_then_served_as_a_sandboxed_png()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);

        var resp = await UploadAsync(admin.Client, "logo-light", [1, 2, 3, 4], "image/png");
        await TestClient.EnsureAsync(resp, HttpStatusCode.Accepted);
        var pending = await admin.Client.GetJsonAsync("/api/admin/organization/images");
        Assert.Equal("Pending", Slot(pending, "logo-light").GetProperty("latest").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, (await admin.Client.GetJsonAsync("/api/branding")).GetProperty("logoLightUrl").ValueKind);

        await ProcessAsync();
        Assert.Single(_scanner.Scanned);
        var branding = await admin.Client.GetJsonAsync("/api/branding");
        var url = branding.GetProperty("logoLightUrl").GetString()!;

        var image = await admin.Client.Http.GetAsync(new Uri(url, UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal(_normalizer.Outputs.Last(), await image.Content.ReadAsByteArrayAsync());
        Assert.Equal("default-src 'none'; sandbox", image.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("immutable", image.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Equal("same-origin", image.Headers.GetValues("Cross-Origin-Resource-Policy").Single());

        // Review M2: only the marked image endpoint gets those headers; every other API answer stays no-store.
        var json = await admin.Client.Http.GetAsync(new Uri("/api/branding", UriKind.Relative));
        Assert.Equal("no-store", json.Headers.CacheControl!.ToString());
        Assert.StartsWith("default-src 'self'", json.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        var missing = await admin.Client.Http.GetAsync(new Uri($"/api/branding/images/{Guid.NewGuid()}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("no-store", missing.Headers.CacheControl!.ToString());

        // The original bytes stay in quarantine; only the normalized PNG is in the media bucket.
        Assert.Contains(_store.AllKeys, k => k.StartsWith(Buckets.MediaUploads + "/", StringComparison.Ordinal));
        Assert.Contains(_store.AllKeys, k => k.StartsWith(Buckets.Media + "/", StringComparison.Ordinal) && k.EndsWith(".png", StringComparison.Ordinal));
        Assert.True(await AuditedAsync(org, AuditActions.BrandingImageReady));

        // Removing it stops serving it.
        await TestClient.EnsureAsync(await admin.Client.DeleteAsync("/api/admin/organization/images/logo-light"), HttpStatusCode.NoContent);
        Assert.Equal(JsonValueKind.Null, (await admin.Client.GetJsonAsync("/api/branding")).GetProperty("logoLightUrl").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.Http.GetAsync(new Uri(url, UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task A_newer_upload_replaces_the_shown_image_and_any_waiting_one()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await UploadAsync(admin.Client, "icon", [1], "image/png");
        await ProcessAsync();
        var first = (await admin.Client.GetJsonAsync("/api/branding")).GetProperty("iconUrl").GetString();

        await UploadAsync(admin.Client, "icon", [2], "image/webp");
        await UploadAsync(admin.Client, "icon", [3], "image/jpeg"); // replaces the waiting [2]
        await ProcessAsync();

        var second = (await admin.Client.GetJsonAsync("/api/branding")).GetProperty("iconUrl").GetString();
        Assert.NotEqual(first, second);
        Assert.Equal([new byte[] { 1 }, [3]], _scanner.Scanned.Select(b => b).ToArray());
        var rows = await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().MediaAssets.AsNoTracking().Where(a => a.Purpose == MediaPurpose.Icon).ToListAsync();
        });
        Assert.Single(rows, r => r.Active);
        Assert.Equal("Replaced by a newer upload.", Assert.Single(rows, r => r.Status == MediaStatus.Rejected).Error);
    }

    [Fact]
    public async Task Simultaneous_uploads_leave_exactly_one_image_and_it_is_the_newest()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var uploads = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => UploadAsync(admin.Client, "logo-light", [(byte)(0x10 + i)], "image/png")));
        Assert.All(uploads, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        await ProcessAsync();
        await ProcessAsync();

        var rows = await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().MediaAssets.AsNoTracking().Where(a => a.Purpose == MediaPurpose.LogoLight).ToListAsync();
        });
        Assert.Equal(6, rows.Count);
        var active = Assert.Single(rows, r => r.Active);
        Assert.Equal(rows.Max(r => r.CreatedAt), active.CreatedAt);
        Assert.Equal(5, rows.Count(r => r.Status == MediaStatus.Rejected && r.Error == "Replaced by a newer upload."));
    }

    [Fact]
    public async Task Infected_or_unreadable_files_are_rejected_with_a_reason_and_never_served()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);

        _scanner.InfectedPrefix = 0x66;
        await UploadAsync(admin.Client, "logo-dark", [0x66, 0x66], "image/png");
        await ProcessAsync();
        var state = Slot(await admin.Client.GetJsonAsync("/api/admin/organization/images"), "logo-dark");
        Assert.Equal("Rejected", state.GetProperty("latest").GetProperty("status").GetString());
        Assert.Contains("virus scanner", state.GetProperty("latest").GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(_normalizer.Seen); // infected bytes never reach the extractor
        Assert.True(await AuditedAsync(org, AuditActions.BrandingImageRejected));

        _normalizer.Reject = "The file is not a readable PNG, JPEG or WebP image.";
        await UploadAsync(admin.Client, "logo-dark", [0x01], "image/png");
        await ProcessAsync();
        state = Slot(await admin.Client.GetJsonAsync("/api/admin/organization/images"), "logo-dark");
        Assert.Equal(_normalizer.Reject, state.GetProperty("latest").GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
    }

    [Fact]
    public async Task A_scanner_outage_retries_instead_of_skipping_the_scan()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        _scanner.Down = true;
        await UploadAsync(admin.Client, "icon", [9], "image/png");
        await ProcessAsync();
        Assert.Empty(_normalizer.Seen);
        var state = Slot(await admin.Client.GetJsonAsync("/api/admin/organization/images"), "icon");
        Assert.Equal("Pending", state.GetProperty("latest").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Uploads_are_admin_only_and_limited_to_png_jpeg_webp_up_to_5_mb()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);

        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(recruiter.Client, "icon", [1], "image/png")).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await UploadAsync(admin.Client, "icon", "<svg/>"u8.ToArray(), "image/svg+xml")).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await UploadAsync(admin.Client, "icon", [1], "text/html")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await UploadAsync(admin.Client, "icon", new byte[MediaAsset.MaxUploadBytes + 1], "image/png")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(admin.Client, "banner", [1], "image/png")).StatusCode);
        Assert.Empty(_store.AllKeys);
    }

    [Fact]
    public async Task Images_of_another_org_are_not_served()
    {
        var orgA = await _api.CreateOrgAsync();
        var orgB = await _api.CreateOrgAsync();
        var adminA = await _api.CreateUserAsync(orgA, Roles.Admin);
        var userB = await _api.CreateUserAsync(orgB, Roles.Recruiter);
        await UploadAsync(adminA.Client, "logo-light", [5], "image/png");
        await ProcessAsync();
        var url = (await adminA.Client.GetJsonAsync("/api/branding")).GetProperty("logoLightUrl").GetString()!;
        Assert.Equal(HttpStatusCode.NotFound, (await userB.Client.Http.GetAsync(new Uri(url, UriKind.Relative))).StatusCode);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_companys_logo_is_its_own_slot_and_leaves_the_groups_logo_alone()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var created = await admin.Client.PostAsync("/api/admin/companies", new { name = "Acme Trading", jobCodePrefix = "ACME" });
        await TestClient.EnsureAsync(created, HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        await TestClient.EnsureAsync(await UploadAsync(admin.Client, "logo-light", [1, 2, 3], "image/png"), HttpStatusCode.Accepted);
        await TestClient.EnsureAsync(await UploadAsync(admin.Client, "logo-light", [4, 5, 6], "image/png", $"/api/admin/companies/{id}/images"), HttpStatusCode.Accepted);
        Assert.Equal(2, await ProcessAsync()); // both shown: one per owner
        var groupUrl = (await admin.Client.GetJsonAsync("/api/branding")).GetProperty("logoLightUrl").GetString();
        var companyActive = Slot(await admin.Client.GetJsonAsync($"/api/admin/companies/{id}/images"), "logo-light").GetProperty("active");
        Assert.NotEqual(groupUrl, companyActive.GetProperty("url").GetString());
        Assert.DoesNotContain((await admin.Client.GetJsonAsync($"/api/admin/companies/{id}/images")).EnumerateArray(), s => s.GetProperty("slot").GetString() == "icon");
        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(admin.Client, "icon", [1], "image/png", $"/api/admin/companies/{id}/images")).StatusCode);

        // Removing the company's logo leaves the group's; a company with a logo can't be deleted.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.DeleteAsync($"/api/admin/companies/{id}")).StatusCode);
        await TestClient.EnsureAsync(await admin.Client.DeleteAsync($"/api/admin/companies/{id}/images/logo-light"), HttpStatusCode.NoContent);
        Assert.Equal(groupUrl, (await admin.Client.GetJsonAsync("/api/branding")).GetProperty("logoLightUrl").GetString());
        await TestClient.EnsureAsync(await admin.Client.DeleteAsync($"/api/admin/companies/{id}"), HttpStatusCode.NoContent);

        // Another org's company is not found.
        var other = await _api.CreateUserAsync(await _api.CreateOrgAsync(), Roles.Admin);
        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(other.Client, "logo-light", [1], "image/png", $"/api/admin/companies/{id}/images")).StatusCode);
    }

    private static async Task<HttpResponseMessage> UploadAsync(TestClient client, string slot, byte[] bytes, string contentType,
        string root = "/api/admin/organization/images")
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri($"{root}/{slot}", UriKind.Relative));
        req.Content = new ByteArrayContent(bytes);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        req.Headers.Add("X-XSRF-TOKEN", await client.AntiforgeryTokenAsync());
        return await client.Http.SendAsync(req);
    }

    private Task<int> ProcessAsync() => _api.InScopeAsync(sp => sp.GetRequiredService<MediaAssetProcessor>().ProcessDueAsync(CancellationToken.None));

    private static JsonElement Slot(JsonElement slots, string name) =>
        slots.EnumerateArray().Single(s => s.GetProperty("slot").GetString() == name);

    private Task<bool> AuditedAsync(Guid org, string action) => _api.InScopeAsync(sp =>
        sp.GetRequiredService<AppDbContext>().AuditLog.AnyAsync(a => a.OrgId == org && a.Action == action));

    public void Dispose() => _api.Dispose();


    private sealed class FakeScanner : IVirusScanner
    {
        public ConcurrentQueue<byte[]> Scanned { get; } = new();
        public byte? InfectedPrefix { get; set; }
        public bool Down { get; set; }

        public Task<ScanVerdict> ScanAsync(byte[] content, CancellationToken ct)
        {
            if (Down) throw new VirusScanException("clamd unreachable.");
            Scanned.Enqueue(content);
            return Task.FromResult(content.Length > 0 && content[0] == InfectedPrefix ? new ScanVerdict(false, "Test.Signature") : new ScanVerdict(true, null));
        }
    }

    private sealed class FakeNormalizer : IImageNormalizer
    {
        public ConcurrentQueue<byte[]> Seen { get; } = new();
        public string? Reject { get; set; }
        public ConcurrentQueue<byte[]> Outputs { get; } = new();

        public Task<NormalizedImage> NormalizeAsync(byte[] content, string kind, CancellationToken ct)
        {
            Seen.Enqueue(content);
            if (Reject is not null) throw new ImageRejectedException(Reject);
            // Output differs per input so content addressing gives distinct keys.
            byte[] png = [.. FakePng, .. content];
            Outputs.Enqueue(png);
            return Task.FromResult(new NormalizedImage(png, 10, 10));
        }
    }
}
