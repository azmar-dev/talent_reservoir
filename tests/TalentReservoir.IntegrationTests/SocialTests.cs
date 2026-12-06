using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Social;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 10 (doc 07, ADR 0017): Admin → Social connect flows and the job Publish tab, against a simulated Facebook
/// Graph and LinkedIn API (WireMock), with the card drawn by the real extractor container.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class SocialTests : IClassFixture<SandboxFixture>, IDisposable
{
    private const string AppSecret = "fb-app-secret-0123456789";
    private const string LinkedInSecret = "li-client-secret-0123456789";
    private const string UserToken = "EAAG-short-user-token";
    private const string LongUserToken = "EAAG-long-user-token";
    private const string PageToken = "EAAG-page-token-777";
    private const string LinkedInToken = "AQX-linkedin-access-token";
    private readonly WireMockServer _fake = WireMockServer.Start();
    private readonly MemoryObjectStore _store = new();
    private readonly FakeLlm _llm = new();
    private readonly TestApi _api;

    public SocialTests(PostgresFixture pg, SandboxFixture sandbox)
    {
        // Read while the host is built; only social code reads these.
        foreach (var key in new[] { "FACEBOOK_GRAPH_URL", "FACEBOOK_DIALOG_URL", "LINKEDIN_API_URL", "LINKEDIN_AUTH_URL" })
            Environment.SetEnvironmentVariable("TALENT_RESERVOIR_" + key, _fake.Url);
        Environment.SetEnvironmentVariable("TALENT_RESERVOIR_LINKEDIN_API", "true");
        var cardSettings = new TalentReservoirSettings
        {
            MeiliUrl = new Uri("http://unused:7700"), S3Endpoint = new Uri("http://unused:3900"), S3Region = "garage", Clamd = sandbox.ClamdUri, ExtractorUrl = sandbox.ExtractorUri,
        };
        _api = new TestApi(pg, services: s =>
        {
            s.AddLlm();
            s.AddSocialPublishing();
            s.RemoveAll<ILlmProviderRouter>();
            s.AddSingleton<ILlmProviderRouter>(new Router(_llm));
            s.RemoveAll<IObjectStore>();
            s.AddSingleton<IObjectStore>(_store);
            s.RemoveAll<JobCardRenderer>();
            s.AddScoped(_ => new JobCardRenderer(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }, cardSettings));
        });
    }

    private readonly List<Guid> _orgs = [];

    public void Dispose()
    {
        // The tests run stages directly, so queued social jobs stay behind in the shared database: remove them, or
        // other classes' pipeline drains would find kinds their hosts do not register.
        foreach (var org in _orgs)
            DbAsync(org, db => db.PipelineJobs.Where(j => j.Kind.StartsWith("social.") || j.Kind.StartsWith("post.")).ExecuteDeleteAsync()).GetAwaiter().GetResult();
        _api.Dispose();
        _fake.Dispose();
    }

    private async Task<Guid> NewOrgAsync()
    {
        var org = await _api.CreateOrgAsync();
        _orgs.Add(org);
        return org;
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private static async Task StepUpAsync(SignedInUser u) =>
        await TestClient.EnsureAsync(await u.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(u.Secret) }), HttpStatusCode.OK);

    private Task<StageOutcome> RunAsync(Guid org, string kind, Guid id) => _api.InScopeAsync(async sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return await sp.GetServices<IPipelineStage>().Single(s => s.Kind == kind).RunAsync(id, PipelinePriority.Live, default);
    });

    private Task<T> DbAsync<T>(Guid org, Func<AppDbContext, Task<T>> action) => _api.InScopeAsync(async sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return await action(sp.GetRequiredService<AppDbContext>());
    });

    private Task<bool> QueuedAsync(Guid org, string kind, Guid id) =>
        DbAsync(org, db => db.PipelineJobs.AnyAsync(j => j.Kind == kind && j.EntityId == id && j.Status == PipelineJobStatus.Pending));

    private static async Task<(Guid Id, string Code)> OpenJobAsync(TestClient client, string title = "Senior Accountant")
    {
        var resp = await client.PostAsync("/api/jobs", new
        {
            title, department = "Finance", location = "Erbil", employmentType = "FullTime", seniority = "Senior",
            descriptionMd = "Keeps the books. Contact hr.lead@example.com or +964 750 123 4567.", requirementsMd = "IFRS", legacy = false,
        });
        await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
        var job = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var id = job.GetProperty("id").GetGuid();
        await TestClient.EnsureAsync(await client.PostAsync($"/api/jobs/{id}/status", new { status = "Open" }), HttpStatusCode.OK);
        return (id, job.GetProperty("code").GetString()!);
    }

    private async Task SetCareersEmailAsync(Guid org) => await DbAsync(org, async db =>
    {
        var o = await db.Organizations.SingleAsync(x => x.Id == org);
        o.SettingsJson = (OrgSettings.FromJson(o.SettingsJson) with { CareersEmail = "careers@example.com" }).ToJson();
        return await db.SaveChangesAsync();
    });

    /// <summary>A post with its text and card made, as the Worker would. <paramref name="text"/>: "template" (written at
    /// once by the API) or "ai" (by the Worker).</summary>
    private async Task<JsonElement> ReadyPostAsync(Guid org, TestClient client, Guid jobId, string channel, string language = "en", string text = "template")
    {
        var created = await client.PostAsync($"/api/jobs/{jobId}/posts", new { channel, language, text });
        await TestClient.EnsureAsync(created, HttpStatusCode.Created);
        var postId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(text == "ai", await QueuedAsync(org, PipelineKinds.PostWrite, postId));
        Assert.True(await QueuedAsync(org, PipelineKinds.PostRender, postId));
        if (text == "ai") await RunAsync(org, PipelineKinds.PostWrite, postId);
        await RunAsync(org, PipelineKinds.PostRender, postId);
        return (await client.GetJsonAsync($"/api/jobs/{jobId}/posts")).GetProperty("posts").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == postId);
    }

    private void FakeFacebookLogin(params (string Id, string Name)[] pages)
    {
        _fake.Given(Request.Create().WithPath("/v23.0/oauth/access_token").UsingPost().WithBody(new WildcardMatcher("*grant_type=fb_exchange_token*")))
            .AtPriority(1).RespondWith(Response.Create().WithBodyAsJson(new { access_token = LongUserToken, token_type = "bearer", expires_in = 5183944 }));
        _fake.Given(Request.Create().WithPath("/v23.0/oauth/access_token").UsingPost().WithBody(new WildcardMatcher("*code=auth-code-1*")))
            .AtPriority(2).RespondWith(Response.Create().WithBodyAsJson(new { access_token = UserToken, token_type = "bearer", expires_in = 3600 }));
        _fake.Given(Request.Create().WithPath("/v23.0/me/accounts").UsingGet().WithHeader("Authorization", "Bearer " + LongUserToken))
            .RespondWith(Response.Create().WithBodyAsJson(new
            {
                data = pages.Select(p => new { id = p.Id, name = p.Name, link = $"https://www.facebook.com/{p.Id}", access_token = PageToken + p.Id }).ToArray(),
            }));
    }

    private async Task<SignedInUser> ConnectedFacebookAsync(Guid org)
    {
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/social/facebook", new { appId = "1234567890", appSecret = AppSecret }), HttpStatusCode.OK);
        FakeFacebookLogin(("555", "Example Careers"));
        var start = await admin.Client.PostJsonAsync("/api/admin/social/facebook/connect");
        var state = Query(start.GetProperty("authorizeUrl").GetString()!)["state"];
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/social/facebook/callback", new { state, code = "auth-code-1" }), HttpStatusCode.OK);
        var account = await DbAsync(org, db => db.SocialAccounts.SingleAsync(a => a.Channel == SocialChannel.Facebook));
        await RunAsync(org, PipelineKinds.SocialConnect, account.Id);
        return admin;
    }

    private async Task<SignedInUser> ConnectedLinkedInAsync(Guid org)
    {
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/social/linkedin",
            new { appId = "86abcdef", appSecret = LinkedInSecret, organizationId = "424242", pageUrl = "https://www.linkedin.com/company/example" }), HttpStatusCode.OK);
        _fake.Given(Request.Create().WithPath("/oauth/v2/accessToken").UsingPost()).RespondWith(Response.Create().WithBodyAsJson(new
        {
            access_token = LinkedInToken, expires_in = 5184000, refresh_token = "AQX-refresh", refresh_token_expires_in = 31536000,
        }));
        _fake.Given(Request.Create().WithPath("/rest/posts").UsingGet()).RespondWith(Response.Create().WithBodyAsJson(new { elements = Array.Empty<object>() }));
        var start = await admin.Client.PostJsonAsync("/api/admin/social/linkedin/connect");
        var url = start.GetProperty("authorizeUrl").GetString()!;
        Assert.Contains("scope=w_organization_social%20r_organization_social", url, StringComparison.Ordinal);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/social/linkedin/callback", new { state = Query(url)["state"], code = "li-code" }), HttpStatusCode.OK);
        var account = await DbAsync(org, db => db.SocialAccounts.SingleAsync(a => a.Channel == SocialChannel.LinkedIn));
        await RunAsync(org, PipelineKinds.SocialConnect, account.Id);
        return admin;
    }

    private static Dictionary<string, string> Query(string url) =>
        new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ---- connect ------------------------------------------------------------------------------------

    [Fact]
    public async Task Facebook_connect_checks_state_and_PKCE_lets_the_admin_pick_a_Page_and_never_returns_tokens()
    {
        var org = await NewOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);

        // App credentials need step-up; the secret is never returned.
        var noStepUp = await admin.Client.PutAsync("/api/admin/social/facebook", new { appId = "1234567890", appSecret = AppSecret });
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(noStepUp));
        await StepUpAsync(admin);
        var saved = await admin.Client.PutAsync("/api/admin/social/facebook", new { appId = "1234567890", appSecret = AppSecret });
        await TestClient.EnsureAsync(saved, HttpStatusCode.OK);
        Assert.DoesNotContain(AppSecret, await saved.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var start = await admin.Client.PostJsonAsync("/api/admin/social/facebook/connect");
        var url = start.GetProperty("authorizeUrl").GetString()!;
        var q = Query(url);
        Assert.StartsWith(_fake.Url + "/v23.0/dialog/oauth?", url, StringComparison.Ordinal);
        Assert.Equal("1234567890", q["client_id"]);
        Assert.Equal("https://talent.test/admin/social/callback/facebook", q["redirect_uri"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal("pages_manage_posts,pages_read_engagement,pages_show_list", q["scope"]);

        // A forged or foreign state is refused; so is another Admin finishing someone else's sign-in.
        var forged = await admin.Client.PostAsync("/api/admin/social/facebook/callback", new { state = "forged", code = "x" });
        Assert.Equal("invalid_state", await TestClient.ProblemCodeAsync(forged));
        var other = await _api.CreateUserAsync(org, Roles.Admin);
        var foreign = await other.Client.PostAsync("/api/admin/social/facebook/callback", new { state = q["state"], code = "x" });
        Assert.Equal("invalid_state", await TestClient.ProblemCodeAsync(foreign));

        FakeFacebookLogin(("555", "Example Careers"), ("777", "Example Group"));
        var back = await admin.Client.PostAsync("/api/admin/social/facebook/callback", new { state = q["state"], code = "auth-code-1" });
        await TestClient.EnsureAsync(back, HttpStatusCode.OK);
        // Single use.
        var again = await admin.Client.PostAsync("/api/admin/social/facebook/callback", new { state = q["state"], code = "auth-code-1" });
        Assert.Equal("invalid_state", await TestClient.ProblemCodeAsync(again));

        var account = await DbAsync(org, db => db.SocialAccounts.SingleAsync(a => a.Channel == SocialChannel.Facebook));
        Assert.Equal(SocialConnectState.Exchanging, account.ConnectState);
        Assert.True(await QueuedAsync(org, PipelineKinds.SocialConnect, account.Id));
        await RunAsync(org, PipelineKinds.SocialConnect, account.Id);

        // The Worker sent the code with the PKCE verifier that matches the challenge, and the secret only in the body.
        var exchange = _fake.LogEntries.Select(e => e.RequestMessage!).First(r => r.Path == "/v23.0/oauth/access_token" && r.Body!.Contains("code=auth-code-1", StringComparison.Ordinal));
        var form = exchange.Body!.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal(q["code_challenge"], Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))));
        Assert.Equal("https://talent.test/admin/social/callback/facebook", form["redirect_uri"]);
        Assert.DoesNotContain(_fake.LogEntries, e => e.RequestMessage!.Url.Contains(AppSecret, StringComparison.Ordinal) || e.RequestMessage.Url.Contains(LongUserToken, StringComparison.Ordinal));
        // appsecret_proof on token calls.
        var pagesCall = _fake.LogEntries.Select(e => e.RequestMessage!).Single(r => r.Path == "/v23.0/me/accounts");
        Assert.Contains("appsecret_proof=" + FacebookClient.AppSecretProof(LongUserToken, AppSecret), pagesCall.Url, StringComparison.Ordinal);

        // Two Pages: the Admin picks one; only ids and names are shown.
        var overview = await admin.Client.GetAsync("/api/admin/social");
        var body = await overview.Content.ReadAsStringAsync();
        foreach (var secret in new[] { AppSecret, UserToken, LongUserToken, PageToken }) Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        var fb = JsonDocument.Parse(body).RootElement.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channel").GetString() == "facebook");
        Assert.Equal("ChoosingPage", fb.GetProperty("connectState").GetString());
        Assert.Equal(["555", "777"], fb.GetProperty("pageChoices").EnumerateArray().Select(p => p.GetProperty("id").GetString()));

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/social/facebook/page", new { pageId = "999" })).StatusCode);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/social/facebook/page", new { pageId = "777" }), HttpStatusCode.OK);
        await RunAsync(org, PipelineKinds.SocialConnect, account.Id);

        account = await DbAsync(org, db => db.SocialAccounts.AsNoTracking().SingleAsync(a => a.Channel == SocialChannel.Facebook));
        Assert.Equal(SocialConnectState.Connected, account.ConnectState);
        Assert.Equal(SocialCapability.Api, account.Capability);
        Assert.Equal("777", account.ExternalId);
        Assert.Equal("Example Group", account.DisplayName);
        Assert.Null(account.PendingEncrypted); // the user token is forgotten once the Page token is stored
        Assert.DoesNotContain(PageToken, Encoding.UTF8.GetString(account.TokenEncrypted!), StringComparison.Ordinal);
        Assert.True(await DbAsync(org, db => db.AuditLog.AnyAsync(a => a.Action == AuditActions.SocialConnected && a.EntityId == account.Id.ToString())));
    }

    [Fact]
    public async Task Only_Admins_manage_connections_and_Hiring_managers_cannot_make_posts()
    {
        var org = await NewOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/social")).StatusCode);
        var (jobId, _) = await OpenJobAsync(recruiter.Client);
        Assert.Equal(HttpStatusCode.OK, (await recruiter.Client.GetAsync($"/api/jobs/{jobId}/posts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.GetAsync($"/api/jobs/{jobId}/posts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PostAsync($"/api/jobs/{jobId}/posts", new { channel = "facebook", language = "en" })).StatusCode);
    }

    // ---- publishing ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_Facebook_post_publishes_once_with_the_card_and_records_its_link()
    {
        var org = await NewOrgAsync();
        await SetCareersEmailAsync(org);
        var admin = await ConnectedFacebookAsync(org);
        var (jobId, code) = await OpenJobAsync(admin.Client);
        var post = await ReadyPostAsync(org, admin.Client, jobId, "facebook");
        var postId = post.GetProperty("id").GetGuid();

        // Written from the job's details: the template, with the apply line and the Job ID.
        Assert.Equal("template", post.GetProperty("textModel").GetString());
        Assert.Contains(code, post.GetProperty("content").GetString()!, StringComparison.Ordinal);
        Assert.Contains("careers@example.com", post.GetProperty("content").GetString()!, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, post.GetProperty("problem").ValueKind);
        // The whole job: description and requirements, not only the title.
        Assert.Contains("Keeps the books.", post.GetProperty("content").GetString()!, StringComparison.Ordinal);
        Assert.Contains("Requirements:\nIFRS", post.GetProperty("content").GetString()!, StringComparison.Ordinal);

        // The card is a real PNG of Facebook's size, served sandboxed.
        var image = await admin.Client.GetAsync(post.GetProperty("imageUrl").GetString()!);
        await TestClient.EnsureAsync(image, HttpStatusCode.OK);
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
        Assert.Contains("sandbox", image.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        var png = await image.Content.ReadAsByteArrayAsync();
        Assert.Equal(1200, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(630, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        var download = await admin.Client.GetAsync(post.GetProperty("imageUrl").GetString()! + "?download=true");
        Assert.Equal($"attachment; filename=\"{code}-facebook.png\"", download.Content.Headers.ContentDisposition!.ToString());

        _fake.Given(Request.Create().WithPath("/v23.0/555/photos").UsingPost().WithHeader("Authorization", "Bearer " + PageToken + "555"))
            .RespondWith(Response.Create().WithBodyAsJson(new { id = "9001", post_id = "555_123456" }));
        var published = await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/publish");
        Assert.Equal("Publishing", published.GetProperty("status").GetString());
        Assert.True(await QueuedAsync(org, PipelineKinds.PostPublish, postId));
        await RunAsync(org, PipelineKinds.PostPublish, postId);

        var stored = await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == postId));
        Assert.Equal(JobPostStatus.Published, stored.Status);
        Assert.Equal("https://www.facebook.com/555_123456", stored.ExternalUrl);
        var sent = _fake.LogEntries.Select(e => e.RequestMessage!).Single(r => r.Path == "/v23.0/555/photos");
        var multipart = Encoding.Latin1.GetString(sent.BodyAsBytes ?? Encoding.UTF8.GetBytes(sent.Body ?? ""));
        Assert.Contains(code, multipart, StringComparison.Ordinal);
        Assert.Contains("appsecret_proof", multipart, StringComparison.Ordinal);
        Assert.Contains(PostRenderStage.ImageKeyFor(org, SHA256.HashData(png)), _store.Keys(Application.Abstractions.Buckets.Media));
        Assert.True(await DbAsync(org, db => db.AuditLog.AnyAsync(a => a.Action == AuditActions.JobPostPublished && a.EntityId == postId.ToString())));

        // A second run (a duplicate job) sends nothing; published posts cannot be changed or deleted.
        await RunAsync(org, PipelineKinds.PostPublish, postId);
        Assert.Single(_fake.LogEntries, e => e.RequestMessage!.Path == "/v23.0/555/photos");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PutAsync($"/api/jobs/{jobId}/posts/{postId}", new { content = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.DeleteAsync($"/api/jobs/{jobId}/posts/{postId}")).StatusCode);
    }

    [Fact]
    public async Task A_publish_interrupted_after_sending_started_is_never_sent_again()
    {
        var org = await NewOrgAsync();
        var admin = await ConnectedFacebookAsync(org);
        var (jobId, _) = await OpenJobAsync(admin.Client);
        var postId = (await ReadyPostAsync(org, admin.Client, jobId, "facebook")).GetProperty("id").GetGuid();
        await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/publish");
        // As if the Worker stopped after marking the send and before recording the answer.
        await DbAsync(org, db => db.JobPosts.Where(p => p.Id == postId).ExecuteUpdateAsync(u => u.SetProperty(p => p.SendStartedAt, DateTimeOffset.UtcNow)));
        await RunAsync(org, PipelineKinds.PostPublish, postId);
        var stored = await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == postId));
        Assert.Equal(JobPostStatus.Failed, stored.Status);
        Assert.Equal(PostPublishStage.Interrupted, stored.Error);
        Assert.DoesNotContain(_fake.LogEntries, e => e.RequestMessage!.Path.EndsWith("/photos", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_post_without_the_Job_ID_is_blocked_by_the_API_and_by_the_Worker()
    {
        var org = await NewOrgAsync();
        var admin = await ConnectedFacebookAsync(org);
        var (jobId, code) = await OpenJobAsync(admin.Client);
        var postId = (await ReadyPostAsync(org, admin.Client, jobId, "facebook")).GetProperty("id").GetGuid();

        var edited = await admin.Client.PutAsync($"/api/jobs/{jobId}/posts/{postId}", new { content = "We are hiring an accountant! Send us your CV." });
        var view = await edited.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(code, view.GetProperty("problem").GetString()!, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("textModel").ValueKind); // a person wrote it now

        var publish = await admin.Client.PostAsync($"/api/jobs/{jobId}/posts/{postId}/publish");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, publish.StatusCode);
        Assert.Equal("not_publishable", await TestClient.ProblemCodeAsync(publish));
        var schedule = await admin.Client.PostAsync($"/api/jobs/{jobId}/posts/{postId}/schedule", new { at = DateTimeOffset.UtcNow.AddHours(1) });
        Assert.Equal("not_publishable", await TestClient.ProblemCodeAsync(schedule));
        var mark = await admin.Client.PostAsync($"/api/jobs/{jobId}/posts/{postId}/mark-posted", new { url = "https://www.facebook.com/555_1" });
        Assert.Equal("not_publishable", await TestClient.ProblemCodeAsync(mark));

        // Even if a post without the Job ID reached the Worker, it is not sent.
        await DbAsync(org, db => db.JobPosts.Where(p => p.Id == postId).ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, JobPostStatus.Publishing)));
        await RunAsync(org, PipelineKinds.PostPublish, postId);
        var stored = await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == postId));
        Assert.Equal(JobPostStatus.Failed, stored.Status);
        Assert.Contains(code, stored.Error!, StringComparison.Ordinal);
        Assert.DoesNotContain(_fake.LogEntries, e => e.RequestMessage!.Path.EndsWith("/photos", StringComparison.Ordinal));

        // With the Job ID back in, it can go.
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/jobs/{jobId}/posts/{postId}", new { content = $"We are hiring! Apply with {code}." }), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/jobs/{jobId}/posts/{postId}/publish")).StatusCode);
    }

    [Fact]
    public async Task LinkedIn_without_API_access_goes_through_the_manual_flow_end_to_end()
    {
        var org = await NewOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var (jobId, code) = await OpenJobAsync(recruiter.Client);
        var posts = await recruiter.Client.GetJsonAsync($"/api/jobs/{jobId}/posts");
        Assert.Equal("NotConfigured", posts.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channel").GetString() == "linkedin").GetProperty("capability").GetString());

        var post = await ReadyPostAsync(org, recruiter.Client, jobId, "linkedin", "ckb");
        var postId = post.GetProperty("id").GetGuid();
        Assert.Contains(code, post.GetProperty("content").GetString()!, StringComparison.Ordinal);
        var png = await (await recruiter.Client.GetAsync(post.GetProperty("imageUrl").GetString()!)).Content.ReadAsByteArrayAsync();
        Assert.Equal(627, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));

        // Not connected: scheduling is refused, "publish" starts the manual flow.
        var schedule = await recruiter.Client.PostAsync($"/api/jobs/{jobId}/posts/{postId}/schedule", new { at = DateTimeOffset.UtcNow.AddHours(1) });
        Assert.Equal("manual_only", await TestClient.ProblemCodeAsync(schedule));
        var manual = await recruiter.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/publish");
        Assert.Equal("ManualPending", manual.GetProperty("status").GetString());
        Assert.False(await QueuedAsync(org, PipelineKinds.PostPublish, postId));

        var wrongSite = await recruiter.Client.PostAsync($"/api/jobs/{jobId}/posts/{postId}/mark-posted", new { url = "https://www.facebook.com/x" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongSite.StatusCode);
        var notHttps = await recruiter.Client.PostAsync($"/api/jobs/{jobId}/posts/{postId}/mark-posted", new { url = "http://www.linkedin.com/feed/update/urn:li:share:1/" });
        Assert.Equal(HttpStatusCode.BadRequest, notHttps.StatusCode);
        var done = await recruiter.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/mark-posted", new { url = "https://www.linkedin.com/feed/update/urn:li:share:7000/" });
        Assert.Equal("Published", done.GetProperty("status").GetString());
        Assert.Equal("https://www.linkedin.com/feed/update/urn:li:share:7000/", done.GetProperty("externalUrl").GetString());
        Assert.True(await DbAsync(org, db => db.AuditLog.AnyAsync(a => a.Action == AuditActions.JobPostMarkedPosted && a.EntityId == postId.ToString() && a.UserId == recruiter.Id)));
        Assert.Empty(_fake.LogEntries);
    }

    [Fact]
    public async Task A_retry_after_a_failure_following_the_code_exchange_does_not_reuse_the_single_use_code()
    {
        var org = await NewOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/social/linkedin",
            new { appId = "86abcdef", appSecret = LinkedInSecret, organizationId = "424242", pageUrl = "https://www.linkedin.com/company/example" }), HttpStatusCode.OK);
        _fake.Given(Request.Create().WithPath("/oauth/v2/accessToken").UsingPost()).RespondWith(Response.Create().WithBodyAsJson(new
        {
            access_token = LinkedInToken, expires_in = 5184000, refresh_token = "AQX-refresh", refresh_token_expires_in = 31536000,
        }));
        // The check after the exchange fails once (LinkedIn briefly down), then works.
        _fake.Given(Request.Create().WithPath("/rest/posts").UsingGet()).InScenario("check").WillSetStateTo("up")
            .RespondWith(Response.Create().WithStatusCode(503));
        _fake.Given(Request.Create().WithPath("/rest/posts").UsingGet()).InScenario("check").WhenStateIs("up")
            .RespondWith(Response.Create().WithBodyAsJson(new { elements = Array.Empty<object>() }));
        var url = (await admin.Client.PostJsonAsync("/api/admin/social/linkedin/connect")).GetProperty("authorizeUrl").GetString()!;
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/social/linkedin/callback", new { state = Query(url)["state"], code = "li-code" }), HttpStatusCode.OK);
        var id = await DbAsync(org, db => db.SocialAccounts.Where(a => a.Channel == SocialChannel.LinkedIn).Select(a => a.Id).SingleAsync());

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(org, PipelineKinds.SocialConnect, id)); // transient: the runner retries
        await RunAsync(org, PipelineKinds.SocialConnect, id);

        var account = await DbAsync(org, db => db.SocialAccounts.AsNoTracking().SingleAsync(a => a.Id == id));
        Assert.Equal(SocialConnectState.Connected, account.ConnectState);
        Assert.Equal(1, _fake.LogEntries.Count(e => e.RequestMessage!.Path == "/oauth/v2/accessToken")); // the code was used once
    }

    [Fact]
    public async Task LinkedIn_with_API_access_uploads_the_card_and_creates_the_post()
    {
        var org = await NewOrgAsync();
        var admin = await ConnectedLinkedInAsync(org);
        var account = await DbAsync(org, db => db.SocialAccounts.AsNoTracking().SingleAsync(a => a.Channel == SocialChannel.LinkedIn));
        Assert.Equal(SocialCapability.Api, account.Capability);
        Assert.NotNull(account.RefreshTokenEncrypted);

        var (jobId, code) = await OpenJobAsync(admin.Client, "C# developer");
        var postId = (await ReadyPostAsync(org, admin.Client, jobId, "linkedin")).GetProperty("id").GetGuid();
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/jobs/{jobId}/posts/{postId}", new { content = $"Join us (Erbil) #hiring #C_sharp\n\nApply with {code}." }), HttpStatusCode.OK);

        _fake.Given(Request.Create().WithPath("/rest/images").WithParam("action", "initializeUpload").UsingPost()).RespondWith(Response.Create().WithBodyAsJson(new
        {
            value = new { uploadUrlExpiresAt = 1, uploadUrl = _fake.Url + "/upload/abc", image = "urn:li:image:C4E" },
        }));
        _fake.Given(Request.Create().WithPath("/upload/abc").UsingPut()).RespondWith(Response.Create().WithStatusCode(201));
        _fake.Given(Request.Create().WithPath("/rest/posts").UsingPost()).RespondWith(Response.Create().WithStatusCode(201).WithHeader("x-restli-id", "urn:li:share:7001"));
        await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/publish");
        await RunAsync(org, PipelineKinds.PostPublish, postId);

        var stored = await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == postId));
        Assert.Equal(JobPostStatus.Published, stored.Status);
        Assert.Equal("https://www.linkedin.com/feed/update/urn:li:share:7001/", stored.ExternalUrl);
        var upload = _fake.LogEntries.Select(e => e.RequestMessage!).Single(r => r.Path == "/upload/abc");
        Assert.Equal(_store.Get(Application.Abstractions.Buckets.Media, stored.ImageKey!), upload.BodyAsBytes);
        var create = _fake.LogEntries.Select(e => e.RequestMessage!).Single(r => r.Path == "/rest/posts" && r.Method == "POST");
        string Header(string name) => create.Headers!.Single(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value.Single();
        Assert.Equal("2.0.0", Header("X-Restli-Protocol-Version"));
        Assert.Equal("202510", Header("LinkedIn-Version"));
        var json = JsonDocument.Parse(create.Body!).RootElement;
        Assert.Equal("urn:li:organization:424242", json.GetProperty("author").GetString());
        Assert.Equal("urn:li:image:C4E", json.GetProperty("content").GetProperty("media").GetProperty("id").GetString());
        Assert.Equal($"Join us \\(Erbil\\) {{hashtag|\\#|hiring}} {{hashtag|\\#|C_sharp}}\n\nApply with {code}.", json.GetProperty("commentary").GetString()!.Replace("\\_", "_", StringComparison.Ordinal));
    }

    // ---- health and scheduling ----------------------------------------------------------------------

    [Fact]
    public async Task A_refused_token_falls_back_to_manual_posting_and_tells_the_admins_once()
    {
        var org = await NewOrgAsync();
        var admin = await ConnectedFacebookAsync(org);
        var account = await DbAsync(org, db => db.SocialAccounts.AsNoTracking().SingleAsync(a => a.Channel == SocialChannel.Facebook));
        _fake.Given(Request.Create().WithPath("/v23.0/me").UsingGet()).RespondWith(Response.Create().WithStatusCode(400).WithBodyAsJson(new
        {
            error = new { message = "Error validating access token: The session has been invalidated.", type = "OAuthException", code = 190 },
        }));
        await RunAsync(org, PipelineKinds.SocialCheck, account.Id);
        await RunAsync(org, PipelineKinds.SocialCheck, account.Id);

        account = await DbAsync(org, db => db.SocialAccounts.AsNoTracking().SingleAsync(a => a.Channel == SocialChannel.Facebook));
        Assert.Equal(SocialCapability.ManualOnly, account.Capability);
        Assert.Contains("connect the Page again", account.LastError!, StringComparison.Ordinal);
        Assert.NotNull(await _api.LatestEmailAsync(admin.Email, "social_disconnected"));
        Assert.Equal(1, await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().SystemEmails.CountAsync(e => e.Kind == "social_disconnected" && e.ToAddress == admin.Email)));

        // Posts now go by hand.
        var (jobId, _) = await OpenJobAsync(admin.Client);
        var postId = (await ReadyPostAsync(org, admin.Client, jobId, "facebook")).GetProperty("id").GetGuid();
        Assert.Equal("ManualPending", (await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/publish")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task LinkedIn_tokens_are_refreshed_a_week_before_they_expire()
    {
        var org = await NewOrgAsync();
        await ConnectedLinkedInAsync(org);
        await DbAsync(org, db => db.SocialAccounts.Where(a => a.Channel == SocialChannel.LinkedIn)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.TokenExpiresAt, DateTimeOffset.UtcNow.AddDays(3))));
        var account = await DbAsync(org, db => db.SocialAccounts.AsNoTracking().SingleAsync(a => a.Channel == SocialChannel.LinkedIn));
        var before = _fake.LogEntries.Count(e => e.RequestMessage!.Path == "/oauth/v2/accessToken");
        await RunAsync(org, PipelineKinds.SocialCheck, account.Id);
        var refresh = _fake.LogEntries.Select(e => e.RequestMessage!).Where(r => r.Path == "/oauth/v2/accessToken").Skip(before).Single();
        Assert.Contains("grant_type=refresh_token", refresh.Body!, StringComparison.Ordinal);
        account = await DbAsync(org, db => db.SocialAccounts.AsNoTracking().SingleAsync(a => a.Channel == SocialChannel.LinkedIn));
        Assert.True(account.TokenExpiresAt > DateTimeOffset.UtcNow.AddDays(30));
        Assert.Equal(SocialCapability.Api, account.Capability);
    }

    [Fact]
    public async Task Scheduled_posts_are_queued_when_due_exactly_once()
    {
        var org = await NewOrgAsync();
        var admin = await ConnectedFacebookAsync(org);
        var (jobId, _) = await OpenJobAsync(admin.Client);
        var postId = (await ReadyPostAsync(org, admin.Client, jobId, "facebook")).GetProperty("id").GetGuid();
        var tooSoon = await admin.Client.PostAsync($"/api/jobs/{jobId}/posts/{postId}/schedule", new { at = DateTimeOffset.UtcNow.AddSeconds(30) });
        Assert.Equal(HttpStatusCode.BadRequest, tooSoon.StatusCode);
        var scheduled = await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/schedule", new { at = DateTimeOffset.UtcNow.AddHours(2) });
        Assert.Equal("Scheduled", scheduled.GetProperty("status").GetString());

        async Task SweepAsync() => await _api.InScopeAsync(async sp =>
        {
            var orgs = await sp.GetRequiredService<SocialDue>().OrgsAsync(default);
            if (!orgs.Contains(org)) return 0;
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            await sp.GetRequiredService<SocialSweep>().RunAsync(default);
            return 1;
        });
        await SweepAsync();
        Assert.False(await QueuedAsync(org, PipelineKinds.PostPublish, postId)); // not due yet

        await DbAsync(org, db => db.JobPosts.Where(p => p.Id == postId).ExecuteUpdateAsync(u => u.SetProperty(p => p.ScheduledAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        await SweepAsync();
        await SweepAsync();
        Assert.Equal(JobPostStatus.Publishing, (await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == postId))).Status);
        Assert.Equal(1, await DbAsync(org, db => db.PipelineJobs.CountAsync(j => j.Kind == PipelineKinds.PostPublish && j.EntityId == postId)));
    }

    [Fact]
    public async Task Closing_a_job_unschedules_its_openings_and_an_opening_for_a_closed_job_is_never_sent()
    {
        var org = await NewOrgAsync();
        var admin = await ConnectedFacebookAsync(org);
        var (jobId, _) = await OpenJobAsync(admin.Client);
        var scheduledId = (await ReadyPostAsync(org, admin.Client, jobId, "facebook")).GetProperty("id").GetGuid();
        await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{scheduledId}/schedule", new { at = DateTimeOffset.UtcNow.AddHours(2) });
        var queuedId = (await ReadyPostAsync(org, admin.Client, jobId, "facebook")).GetProperty("id").GetGuid();
        await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{queuedId}/publish");

        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/jobs/{jobId}/status", new { status = "Closed" }), HttpStatusCode.OK);
        var scheduled = await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == scheduledId));
        Assert.Equal(JobPostStatus.Draft, scheduled.Status);
        Assert.Null(scheduled.ScheduledAt);
        Assert.True(await DbAsync(org, db => db.AuditLog.AnyAsync(e => e.Action == AuditActions.JobPostCancelled && e.EntityId == scheduledId.ToString())));

        // Already queued when the job closed: the Worker refuses it and nothing reaches Facebook.
        await RunAsync(org, PipelineKinds.PostPublish, queuedId);
        var queued = await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == queuedId));
        Assert.Equal(JobPostStatus.Failed, queued.Status);
        Assert.Contains("no longer open", queued.Error);
        Assert.Null(queued.SendStartedAt); // set just before a send: never reached
    }

    [Fact]
    public async Task A_post_changed_by_someone_else_meanwhile_is_not_overwritten()
    {
        var org = await NewOrgAsync();
        var admin = await ConnectedFacebookAsync(org);
        var (jobId, _) = await OpenJobAsync(admin.Client);
        var postId = (await ReadyPostAsync(org, admin.Client, jobId, "facebook")).GetProperty("id").GetGuid();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var db = sp.GetRequiredService<AppDbContext>();
            var stale = await db.JobPosts.SingleAsync(p => p.Id == postId);
            // Another request publishes it first.
            await DbAsync(org, other => other.JobPosts.Where(p => p.Id == postId).ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, JobPostStatus.Published)));
            stale.Status = JobPostStatus.Publishing;
            return await db.SaveChangesAsync();
        }));
        Assert.Equal(JobPostStatus.Published, (await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == postId))).Status);
    }

    // ---- AI text and the filled update --------------------------------------------------------------

    [Fact]
    public async Task The_AI_writes_from_redacted_job_fields_without_the_careers_email_and_the_server_adds_the_apply_line()
    {
        var org = await NewOrgAsync();
        await SetCareersEmailAsync(org);
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var (jobId, code) = await OpenJobAsync(admin.Client);
        _llm.Enabled = true;
        _llm.Answer = $"نەژمێریاری باڵا لە هەولێر.\n\n{PostRules.ApplyPlaceholder}\n\n#کار";
        var post = await ReadyPostAsync(org, admin.Client, jobId, "facebook", "ckb", text: "ai");

        var request = _llm.Requests.Single();
        Assert.Equal("post_writing.v3", request.PromptVersion);
        Assert.Equal("post_text.v1", request.SchemaName);
        Assert.Contains(code, request.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("Kurdish", request.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", request.SystemPrompt.Replace("{{APPLY}}", "", StringComparison.Ordinal), StringComparison.Ordinal);
        foreach (var contact in new[] { "careers@example.com", "hr.lead@example.com", "750 123 4567" })
            Assert.DoesNotContain(contact, request.Input + request.SystemPrompt, StringComparison.Ordinal);

        var content = post.GetProperty("content").GetString()!;
        Assert.Contains(PostRules.ApplyLine("ckb", "careers@example.com", code, "Senior Accountant"), content, StringComparison.Ordinal);
        Assert.DoesNotContain(PostRules.ApplyPlaceholder, content, StringComparison.Ordinal);
        Assert.Equal("fake-model", post.GetProperty("textModel").GetString());
        Assert.Equal("post_writing.v3", post.GetProperty("textPromptVersion").GetString());
    }

    [Fact]
    public async Task Each_part_is_made_on_its_own_and_an_ai_failure_is_shown_at_once_keeping_the_text()
    {
        var org = await NewOrgAsync();
        await SetCareersEmailAsync(org);
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var (jobId, code) = await OpenJobAsync(admin.Client);

        // Only the image: no text yet, nothing written.
        var created = await admin.Client.PostAsync($"/api/jobs/{jobId}/posts", new { channel = "facebook", language = "en", text = "none", image = true });
        await TestClient.EnsureAsync(created, HttpStatusCode.Created);
        var post = await created.Content.ReadFromJsonAsync<JsonElement>();
        var postId = post.GetProperty("id").GetGuid();
        Assert.Equal(("None", ""), (post.GetProperty("textStatus").GetString(), post.GetProperty("content").GetString()));
        Assert.False(await QueuedAsync(org, PipelineKinds.PostWrite, postId));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync($"/api/jobs/{jobId}/posts", new { channel = "facebook", language = "en", text = "none", image = false })).StatusCode);

        // From the job's details: at once, with the apply line (careers email and the subject with the Job ID).
        var template = await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/template-text");
        Assert.Equal(("Ready", "template"), (template.GetProperty("textStatus").GetString(), template.GetProperty("textModel").GetString()));
        Assert.Contains(PostRules.ApplyLine("en", "careers@example.com", code, "Senior Accountant"), template.GetProperty("content").GetString()!, StringComparison.Ordinal);

        // With the AI failing (here: none routed): the reason at once, the text kept, and nothing retried.
        _llm.Enabled = false;
        await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/regenerate-text");
        Assert.Equal(StageOutcome.Done, await RunStageAsync(org, postId));
        var failed = (await admin.Client.GetJsonAsync($"/api/jobs/{jobId}/posts")).GetProperty("posts").EnumerateArray().Single();
        Assert.Equal("Failed", failed.GetProperty("textStatus").GetString());
        Assert.Contains("No AI provider", failed.GetProperty("textError").GetString()!, StringComparison.Ordinal);
        Assert.Equal(template.GetProperty("content").GetString(), failed.GetProperty("content").GetString());

        // A person's text saved while the AI writes wins over its answer.
        _llm.Enabled = true;
        _llm.Answer = $"AI text {code}";
        await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/regenerate-text");
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/jobs/{jobId}/posts/{postId}", new { content = $"My own words {code}" }), HttpStatusCode.OK);
        await RunStageAsync(org, postId);
        var kept = (await admin.Client.GetJsonAsync($"/api/jobs/{jobId}/posts")).GetProperty("posts").EnumerateArray().Single();
        Assert.Equal($"My own words {code}", kept.GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Null, kept.GetProperty("textError").ValueKind);
    }

    private Task<StageOutcome> RunStageAsync(Guid org, Guid postId) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return sp.GetServices<IPipelineStage>().Single(s => s.Kind == PipelineKinds.PostWrite).RunAsync(postId, PipelinePriority.Live, CancellationToken.None);
    });

    [Fact]
    public async Task Closing_a_job_posts_a_filled_update_only_when_the_organization_turned_it_on()
    {
        var org = await NewOrgAsync();
        var admin = await ConnectedFacebookAsync(org);
        var (jobId, code) = await OpenJobAsync(admin.Client);
        var postId = (await ReadyPostAsync(org, admin.Client, jobId, "facebook", "ar")).GetProperty("id").GetGuid();
        await admin.Client.PostJsonAsync($"/api/jobs/{jobId}/posts/{postId}/mark-posted", new { url = "https://www.facebook.com/555_1" });

        var (otherJob, _) = await OpenJobAsync(admin.Client, "Driver");
        var otherPost = (await ReadyPostAsync(org, admin.Client, otherJob, "facebook")).GetProperty("id").GetGuid();
        await admin.Client.PostJsonAsync($"/api/jobs/{otherJob}/posts/{otherPost}/mark-posted", new { url = "https://www.facebook.com/555_2" });
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/jobs/{otherJob}/status", new { status = "Closed" }), HttpStatusCode.OK);
        Assert.Equal(1, await DbAsync(org, db => db.JobPosts.CountAsync(p => p.JobId == otherJob))); // off by default

        var options = await admin.Client.SendAsync(HttpMethod.Put, "/api/admin/social/options", new { announceFilled = true });
        Assert.True((await options.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("announceFilled").GetBoolean());
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/jobs/{jobId}/status", new { status = "Closed" }), HttpStatusCode.OK);
        var filled = await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.JobId == jobId && p.Kind == JobPostKind.Filled));
        Assert.Equal("ar", filled.Language);
        Assert.Equal(JobPostStatus.Publishing, filled.Status);
        Assert.Contains(code, filled.Content, StringComparison.Ordinal);
        Assert.True(await QueuedAsync(org, PipelineKinds.PostPublish, filled.Id));

        // A text post on the Page's feed.
        _fake.Given(Request.Create().WithPath("/v23.0/555/feed").UsingPost()).RespondWith(Response.Create().WithBodyAsJson(new { id = "555_999" }));
        await RunAsync(org, PipelineKinds.PostPublish, filled.Id);
        Assert.Equal("https://www.facebook.com/555_999", (await DbAsync(org, db => db.JobPosts.AsNoTracking().SingleAsync(p => p.Id == filled.Id))).ExternalUrl);
    }

    // ---- the job post image design (ADR 0025) -------------------------------------------------------

    private static (int Width, int Height) PngSize(byte[] png) =>
        (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));

    private static object Design(string layout = "banner", string size = "square") => new
    {
        layout, size, useBrandColors = false, primary = "#1d4ed8", accent = "#DC2626",
        showLogo = true, showOrgName = true, showDetails = true, showTagline = true, showHighlights = true, showApply = true,
        words = new Dictionary<string, object> { ["en"] = new { headline = "  Join us!  ", tagline = "", button = (string?)null } },
        highlights = new[] { new { icon = "rocket", labels = new Dictionary<string, string> { ["en"] = "Fast growth", ["ar"] = "  " } } },
    };

    [Fact]
    public async Task Admins_save_a_card_design_that_is_checked_and_stored_trimmed()
    {
        var org = await NewOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);

        var initial = await admin.Client.GetJsonAsync("/api/admin/social/card");
        Assert.Equal("classic", initial.GetProperty("design").GetProperty("layout").GetString());
        Assert.Equal("We're hiring now!", initial.GetProperty("defaults").GetProperty("banner").GetProperty("en").GetProperty("headline").GetString());
        Assert.Contains("rocket", initial.GetProperty("icons").EnumerateArray().Select(i => i.GetString()));

        var saved = (await admin.Client.SendAsync(HttpMethod.Put, "/api/admin/social/card", Design()));
        await TestClient.EnsureAsync(saved, HttpStatusCode.OK);
        var design = (await admin.Client.GetJsonAsync("/api/admin/social/card")).GetProperty("design");
        Assert.Equal("banner", design.GetProperty("layout").GetString());
        Assert.Equal("#1D4ED8", design.GetProperty("primary").GetString());
        var en = design.GetProperty("words").GetProperty("en");
        Assert.Equal("Join us!", en.GetProperty("headline").GetString());
        Assert.Equal(JsonValueKind.Null, en.GetProperty("tagline").ValueKind); // empty: the built-in wording
        var labels = design.GetProperty("highlights")[0].GetProperty("labels");
        Assert.False(labels.TryGetProperty("ar", out _));
        Assert.True(await DbAsync(org, db => db.AuditLog.AnyAsync(a => a.Action == AuditActions.SocialSettingsChanged)));

        // Admin → Organization sends the settings it loaded earlier: that copy never undoes the design (review M1).
        var organization = await admin.Client.GetJsonAsync("/api/admin/organization");
        var stale = JsonNode.Parse(organization.GetRawText())!.AsObject();
        stale["settings"]!["socialCard"] = JsonNode.Parse("""{"layout":"minimal","size":"portrait"}""");
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/organization", new { name = stale["name"]!.GetValue<string>(), settings = stale["settings"] }), HttpStatusCode.NoContent);
        Assert.Equal("banner", (await admin.Client.GetJsonAsync("/api/admin/social/card")).GetProperty("design").GetProperty("layout").GetString());
        // A null in the design is a 400, not a server error (review L3).
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PutAsync("/api/admin/social/card", new { layout = "classic", size = "square", words = (object?)null })).StatusCode);

        foreach (var bad in new object[]
        {
            new { layout = "fancy", size = "square", useBrandColors = true },
            new { layout = "classic", size = "huge", useBrandColors = true },
            new { layout = "classic", size = "square", useBrandColors = false, primary = "blue" },
            new { layout = "classic", size = "square", useBrandColors = true, words = new Dictionary<string, object> { ["fr"] = new { headline = "x" } } },
            new { layout = "classic", size = "square", useBrandColors = true, words = new Dictionary<string, object> { ["en"] = new { headline = new string('x', 61) } } },
            new { layout = "classic", size = "square", useBrandColors = true, highlights = Enumerable.Repeat(new { icon = "star" }, 4) },
            new { layout = "classic", size = "square", useBrandColors = true, highlights = new[] { new { icon = "skull" } } },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PutAsync("/api/admin/social/card", bad)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PutAsync("/api/admin/social/card", Design())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync("/api/admin/social/card/previews", new { design = Design(), language = "en" })).StatusCode);
    }

    [Fact]
    public async Task A_preview_is_drawn_by_the_extractor_for_its_requester_only_and_a_newer_one_replaces_it()
    {
        var org = await NewOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var other = await _api.CreateUserAsync(org, Roles.Admin);

        async Task<Guid> AskAsync(object design, string language)
        {
            var resp = await admin.Client.PostAsync("/api/admin/social/card/previews", new { design, language });
            await TestClient.EnsureAsync(resp, HttpStatusCode.Accepted);
            var id = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.True(await QueuedAsync(org, PipelineKinds.CardPreview, id));
            return id;
        }

        var first = await AskAsync(Design("banner", "portrait"), "ar");
        await RunAsync(org, PipelineKinds.CardPreview, first);
        var view = await admin.Client.GetJsonAsync($"/api/admin/social/card/previews/{first}");
        Assert.Equal("Ready", view.GetProperty("status").GetString());
        var image = await admin.Client.GetAsync($"/api/admin/social/card/previews/{first}/image");
        await TestClient.EnsureAsync(image, HttpStatusCode.OK);
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
        Assert.Equal((1080, 1350), PngSize(await image.Content.ReadAsByteArrayAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/admin/social/card/previews/{first}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/admin/social/card/previews/{first}/image")).StatusCode);

        // A newer request replaces it; the older one's queued drawing finds nothing to do.
        var second = await AskAsync(Design("minimal", "landscape"), "en");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync($"/api/admin/social/card/previews/{first}/image")).StatusCode);
        var third = await AskAsync(Design("split", "square"), "ckb");
        await RunAsync(org, PipelineKinds.CardPreview, second);
        Assert.Equal("Failed", (await admin.Client.GetJsonAsync($"/api/admin/social/card/previews/{second}")).GetProperty("status").GetString());
        await RunAsync(org, PipelineKinds.CardPreview, third);
        var png = await (await admin.Client.GetAsync($"/api/admin/social/card/previews/{third}/image")).Content.ReadAsByteArrayAsync();
        Assert.Equal((1080, 1080), PngSize(png));
        Assert.Equal(1, await DbAsync(org, db => db.CardPreviews.CountAsync(p => p.Image != null)));

        // An invalid design is refused before anything is queued.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/social/card/previews", new { design = new { layout = "x" }, language = "en" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/social/card/previews", new { design = Design(), language = "fr" })).StatusCode);
    }

    [Fact]
    public async Task Post_images_follow_the_saved_design_size_and_layout()
    {
        var org = await NewOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await SetCareersEmailAsync(org);
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/social/card", Design("split", "square")), HttpStatusCode.OK);
        var (jobId, _) = await OpenJobAsync(admin.Client);
        var post = await ReadyPostAsync(org, admin.Client, jobId, "facebook");
        var png = await (await admin.Client.GetAsync(post.GetProperty("imageUrl").GetString()!)).Content.ReadAsByteArrayAsync();
        Assert.Equal((1080, 1080), PngSize(png));
        var facebook = (await admin.Client.GetJsonAsync($"/api/jobs/{jobId}/posts")).GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channel").GetString() == "facebook");
        Assert.Equal(1080, facebook.GetProperty("cardWidth").GetInt32());
    }

    // ---- fakes --------------------------------------------------------------------------------------

    private sealed class FakeLlm : ILlmProvider
    {
        public bool Enabled { get; set; }
        public string Answer { get; set; } = "";
        public ConcurrentQueue<LlmJsonRequest> Requests { get; } = new();
        public string Id => "fake";
        public LlmDataPolicy DataPolicy => LlmDataPolicy.NoTraining;

        public Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            var value = (T)(object)JsonSerializer.SerializeToElement(new { text = Answer });
            return Task.FromResult(new LlmResult<T>(value, "fake-model", 100, 50));
        }

        public Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct) => throw new NotSupportedException();
        public Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Routes post writing to the fake only while a test turns it on; otherwise no provider (the template).</summary>
    private sealed class Router(FakeLlm llm) : ILlmProviderRouter
    {
        public Task<ILlmProvider?> ProviderForAsync(string purpose, CancellationToken ct) => Task.FromResult<ILlmProvider?>(llm.Enabled ? llm : null);
    }

}
