using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>Phase 2: job codes, rubric round trip, lifecycle, roles and tenant isolation.</summary>
[Collection(PostgresGroup.Name)]
public sealed class JobTests(PostgresFixture pg) : IDisposable
{
    private readonly TestApi _api = new(pg);
    private static readonly int Year = DateTimeOffset.UtcNow.Year; // test orgs use UTC
    private static readonly string[] KnockoutC2 = ["c2"];

    private static object NewJob(string title = "Accountant", bool legacy = false, DateTimeOffset? opensAt = null, DateTimeOffset? closesAt = null) => new
    {
        title, department = "Finance", location = "Head office", employmentType = "FullTime", seniority = "Senior",
        descriptionMd = "Keeps the books.", requirementsMd = "IFRS", legacy, opensAt, closesAt, legacyAliases = new[] { "accountant vacancy" },
    };

    private static async Task<JsonElement> CreateAsync(TestClient client, object? body = null)
    {
        var resp = await client.PostAsync("/api/jobs", body ?? NewJob());
        await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<SignedInUser> AdminAsync(Guid? org = null) => await _api.CreateUserAsync(org ?? await _api.CreateOrgAsync(), Roles.Admin);

    [Fact]
    public async Task New_jobs_get_consecutive_codes_with_a_valid_check_character()
    {
        var admin = await AdminAsync();
        var codes = new List<string>();
        for (var i = 0; i < 3; i++) codes.Add((await CreateAsync(admin.Client)).GetProperty("code").GetString()!);

        Assert.Equal([JobCode.Format("JOB", Year, 1), JobCode.Format("JOB", Year, 2), JobCode.Format("JOB", Year, 3)], codes);
        var job = await CreateAsync(admin.Client);
        Assert.Equal("Draft", job.GetProperty("status").GetString());
        Assert.Equal($"{job.GetProperty("code").GetString()} – Accountant", job.GetProperty("applySubject").GetString());
        Assert.Equal(1, job.GetProperty("rubricVersion").GetInt32());
        Assert.Equal(["accountant vacancy"], job.GetProperty("legacyAliases").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public async Task The_job_list_sorts_by_any_column_in_either_direction_with_empty_values_last()
    {
        var admin = await AdminAsync();
        var first = await CreateAsync(admin.Client, NewJob("Charlie role", opensAt: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var second = await CreateAsync(admin.Client, NewJob("alpha role"));
        var third = await CreateAsync(admin.Client, NewJob("Bravo role", opensAt: new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        string Id(JsonElement j) => j.GetProperty("id").GetString()!;
        async Task<List<string>> ListAsync(string query) =>
            [.. (await admin.Client.GetJsonAsync("/api/jobs" + query)).EnumerateArray().Select(j => j.GetProperty("id").GetString()!)];

        Assert.Equal([Id(third), Id(second), Id(first)], await ListAsync(""));                         // newest Job ID first
        Assert.Equal([Id(first), Id(second), Id(third)], await ListAsync("?sort=Code&dir=Asc"));
        Assert.Equal([Id(second), Id(third), Id(first)], await ListAsync("?sort=Title&dir=Asc"));     // case does not matter
        Assert.Equal([Id(first), Id(third), Id(second)], await ListAsync("?sort=Title&dir=Desc"));
        Assert.Equal([Id(third), Id(first), Id(second)], await ListAsync("?sort=Opens&dir=Asc"));     // no date: last
        Assert.Equal([Id(first), Id(third), Id(second)], await ListAsync("?sort=Opens&dir=Desc"));    // and still last
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.GetAsync("/api/jobs?sort=Salary")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.GetAsync("/api/jobs?sort=Title&dir=Sideways")).StatusCode);
    }

    [Fact]
    public async Task Simultaneous_creations_get_unique_codes_and_each_org_counts_separately()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await AdminAsync(org);
        var created = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => CreateAsync(admin.Client, NewJob($"Job {i}"))));
        var codes = created.Select(c => c.GetProperty("code").GetString()!).ToList();
        Assert.Equal(12, codes.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 12).Select(s => JobCode.Format("JOB", Year, s)).Order(), codes.Order());

        var other = await AdminAsync();
        Assert.Equal(JobCode.Format("JOB", Year, 1), (await CreateAsync(other.Client)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_organizations_prefix_is_used_and_codes_with_an_older_prefix_still_match()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await AdminAsync(org);
        var old = await CreateAsync(admin.Client);
        await _api.InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var o = await db.Organizations.SingleAsync(x => x.Id == org);
            o.SettingsJson = (OrgSettings.FromJson(o.SettingsJson) with { JobCodePrefix = "HR" }).ToJson();
            return await db.SaveChangesAsync();
        });
        var hr = await CreateAsync(admin.Client);
        Assert.Equal(JobCode.Format("HR", Year, 1), hr.GetProperty("code").GetString()); // each prefix numbers its own (ADR 0026)

        var found = await MatchAsync(admin.Client, $"RE: {old.GetProperty("code").GetString()} and {hr.GetProperty("code").GetString()}");
        Assert.Equal(["Exact", "Exact"], found.Select(f => f.GetProperty("match").GetString()));
    }

    private static async Task<List<JsonElement>> MatchAsync(TestClient client, string subject) =>
        (await client.PostJsonAsync("/api/jobs/match-subject", new { subject })).EnumerateArray().ToList();

    [Fact]
    public async Task Subjects_resolve_exactly_or_probably_and_only_open_jobs_match_without_a_valid_check()
    {
        var admin = await AdminAsync();
        var draft = await CreateAsync(admin.Client);
        var open = await CreateAsync(admin.Client, NewJob("Driver"));
        var openId = open.GetProperty("id").GetGuid();
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/jobs/{openId}/status", new { status = "Open" }), HttpStatusCode.OK);
        var draftCode = draft.GetProperty("code").GetString()!;
        var openSeq = int.Parse(open.GetProperty("code").GetString()!.Split('-')[2], System.Globalization.CultureInfo.InvariantCulture);
        var draftSeq = int.Parse(draftCode.Split('-')[2], System.Globalization.CultureInfo.InvariantCulture);

        var exact = Assert.Single(await MatchAsync(admin.Client, $"Application {draftCode.ToLowerInvariant()}"));
        Assert.Equal(("Exact", draft.GetProperty("id").GetGuid()), (exact.GetProperty("match").GetString(), exact.GetProperty("jobId").GetGuid()));

        var probable = Assert.Single(await MatchAsync(admin.Client, $"FW: job-{Year}-{openSeq} driver"));
        Assert.Equal(("Probable", openId), (probable.GetProperty("match").GetString(), probable.GetProperty("jobId").GetGuid()));

        Assert.Empty(await MatchAsync(admin.Client, $"job-{Year}-{draftSeq} accountant")); // draft and no check character
        Assert.Empty(await MatchAsync(admin.Client, $"JOB-{Year}-9999")); // no such job
    }

    [Fact]
    public async Task The_rubric_round_trips_and_a_stale_save_is_refused()
    {
        var admin = await AdminAsync();
        var job = await CreateAsync(admin.Client);
        var id = job.GetProperty("id").GetGuid();
        var rubric = new
        {
            criteria = new object[]
            {
                new { id = "c1", kind = "skill", value = " IFRS ", importance = "must", weight = 3 },
                new { id = "c2", kind = "years_experience", min = 5, importance = "must", weight = 3 },
                new { id = "c3", kind = "education", minLevel = "Bachelor", fields = new[] { "Accounting", "Finance" }, importance = "must", weight = 2 },
                new { id = "c4", kind = "language", value = "English", minLevel = "Professional", importance = "nice", weight = 1 },
                new { id = "c5", kind = "certification", value = "CPA", importance = "nice", weight = 1 },
                new { id = "c6", kind = "custom", text = "Experience in a refinery environment", importance = "nice", weight = 2 },
            },
            knockout = new[] { "c1", "c2" },
        };

        var saved = await admin.Client.PutAsync($"/api/jobs/{id}/rubric", new { baseVersion = 1, rubric });
        await TestClient.EnsureAsync(saved, HttpStatusCode.OK);
        var body = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("rubricVersion").GetInt32());

        var read = (await admin.Client.GetJsonAsync($"/api/jobs/{id}")).GetProperty("rubric");
        Assert.Equal(2, read.GetProperty("version").GetInt32());
        var criteria = read.GetProperty("criteria").EnumerateArray().ToList();
        Assert.Equal(6, criteria.Count);
        Assert.Equal("IFRS", criteria[0].GetProperty("value").GetString()); // trimmed
        Assert.Equal(5m, criteria[1].GetProperty("min").GetDecimal());
        Assert.Equal(["Accounting", "Finance"], criteria[2].GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal("Professional", criteria[3].GetProperty("minLevel").GetString());
        Assert.Equal(["c1", "c2"], read.GetProperty("knockout").EnumerateArray().Select(k => k.GetString()));

        // Sending back what was read changes nothing; an edit from the old version is refused.
        var same = await admin.Client.PutAsync($"/api/jobs/{id}/rubric", new { baseVersion = 2, rubric = read });
        Assert.Equal(2, (await same.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rubricVersion").GetInt32());
        var stale = await admin.Client.PutAsync($"/api/jobs/{id}/rubric", new { baseVersion = 1, rubric = new { criteria = Array.Empty<object>(), knockout = Array.Empty<string>() } });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("rubric_stale", await TestClient.ProblemCodeAsync(stale));

        // Stored in the documented snake_case shape.
        var stored = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().Database
            .SqlQuery<string>($"SELECT rubric::text AS \"Value\" FROM jobs WHERE id = {id}").SingleAsync());
        Assert.Contains("\"min_level\": \"Bachelor\"", stored, StringComparison.Ordinal);
        Assert.Contains("\"version\": 2", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_rubrics_and_protected_attributes_are_rejected_by_field()
    {
        var admin = await AdminAsync();
        var id = (await CreateAsync(admin.Client)).GetProperty("id").GetGuid();
        var resp = await admin.Client.PutAsync($"/api/jobs/{id}/rubric", new
        {
            baseVersion = 1,
            rubric = new
            {
                criteria = new object[]
                {
                    new { id = "c1", kind = "custom", text = "Male applicants under 30 years old", importance = "must", weight = 3 },
                    new { id = "c2", kind = "skill", value = "Excel", importance = "nice", weight = 9 },
                },
                knockout = KnockoutC2,
            },
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var errors = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("rubric.criteria[0].text", out _));
        Assert.True(errors.TryGetProperty("rubric.criteria[1].weight", out _));
        Assert.True(errors.TryGetProperty("rubric.knockout", out _));
    }

    [Fact]
    public async Task The_status_lifecycle_is_enforced_and_archived_jobs_are_read_only()
    {
        var admin = await AdminAsync();
        var job = await CreateAsync(admin.Client);
        var id = job.GetProperty("id").GetGuid();
        Assert.Equal(["Open", "Archived"], job.GetProperty("nextStatuses").EnumerateArray().Select(s => s.GetString()));

        async Task<HttpResponseMessage> Move(string status) => await admin.Client.PostAsync($"/api/jobs/{id}/status", new { status });
        var bad = await Move("Closed");
        Assert.Equal(HttpStatusCode.Conflict, bad.StatusCode);
        Assert.Equal("invalid_status", await TestClient.ProblemCodeAsync(bad));

        var opened = await (await Move("Open")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Open", opened.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, opened.GetProperty("opensAt").ValueKind);
        var closed = await (await Move("Closed")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(JsonValueKind.Null, closed.GetProperty("closesAt").ValueKind);
        await TestClient.EnsureAsync(await Move("Archived"), HttpStatusCode.OK);

        var edit = await admin.Client.PutAsync($"/api/jobs/{id}", NewJob("Renamed"));
        Assert.Equal("job_archived", await TestClient.ProblemCodeAsync(edit));
        var rubric = await admin.Client.PutAsync($"/api/jobs/{id}/rubric", new { baseVersion = 1, rubric = new { criteria = Array.Empty<object>(), knockout = Array.Empty<string>() } });
        Assert.Equal(HttpStatusCode.Conflict, rubric.StatusCode);

        await TestClient.EnsureAsync(await Move("Closed"), HttpStatusCode.OK);
        var renamed = await admin.Client.PutAsync($"/api/jobs/{id}", NewJob("Renamed"));
        await TestClient.EnsureAsync(renamed, HttpStatusCode.OK);
        Assert.Equal("Renamed", (await renamed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());

        var audit = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking()
            .Where(a => a.EntityId == id.ToString() && a.Action == AuditActions.JobStatusChanged).CountAsync());
        Assert.Equal(4, audit);
    }

    [Fact]
    public async Task Legacy_jobs_need_a_date_range_and_never_open()
    {
        var admin = await AdminAsync();
        var missing = await admin.Client.PostAsync("/api/jobs", NewJob(legacy: true));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var from = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var legacy = await CreateAsync(admin.Client, NewJob("Accountant 2024", legacy: true, opensAt: from, closesAt: from.AddMonths(3)));
        Assert.Equal(("Legacy", true), (legacy.GetProperty("status").GetString(), legacy.GetProperty("isLegacy").GetBoolean()));
        Assert.Equal(["Archived"], legacy.GetProperty("nextStatuses").EnumerateArray().Select(s => s.GetString()));
        var id = legacy.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync($"/api/jobs/{id}/status", new { status = "Open" })).StatusCode);
        var noDates = await admin.Client.PutAsync($"/api/jobs/{id}", NewJob("Accountant 2024"));
        Assert.Equal(HttpStatusCode.BadRequest, noDates.StatusCode);

        var reversed = await admin.Client.PostAsync("/api/jobs", NewJob(opensAt: from, closesAt: from.AddDays(-1)));
        Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
        var empty = await admin.Client.PostAsync("/api/jobs", new { title = "" });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task Hiring_managers_see_only_assigned_jobs_and_cannot_change_them()
    {
        var org = await _api.CreateOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        var a = (await CreateAsync(recruiter.Client, NewJob("Assigned"))).GetProperty("id").GetGuid();
        var b = (await CreateAsync(recruiter.Client, NewJob("Not assigned"))).GetProperty("id").GetGuid();

        Assert.Empty((await manager.Client.GetJsonAsync("/api/jobs")).EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PostAsync("/api/jobs", NewJob())).StatusCode);

        var access = await recruiter.Client.GetJsonAsync($"/api/jobs/{a}/access");
        Assert.Equal([manager.Id], access.GetProperty("available").EnumerateArray().Select(u => u.GetProperty("id").GetGuid()));
        await TestClient.EnsureAsync(await recruiter.Client.PutAsync($"/api/jobs/{a}/access", new { userIds = new[] { manager.Id } }), HttpStatusCode.NoContent);
        var notManager = await recruiter.Client.PutAsync($"/api/jobs/{a}/access", new { userIds = new[] { recruiter.Id } });
        Assert.Equal(HttpStatusCode.BadRequest, notManager.StatusCode);

        var visible = (await manager.Client.GetJsonAsync("/api/jobs")).EnumerateArray().Select(j => j.GetProperty("id").GetGuid()).ToList();
        Assert.Equal([a], visible);
        await TestClient.EnsureAsync(await manager.Client.GetAsync($"/api/jobs/{a}"), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.Client.GetAsync($"/api/jobs/{b}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PutAsync($"/api/jobs/{a}", NewJob())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.GetAsync($"/api/jobs/{a}/access")).StatusCode);

        await TestClient.EnsureAsync(await recruiter.Client.PutAsync($"/api/jobs/{a}/access", new { userIds = Array.Empty<Guid>() }), HttpStatusCode.NoContent);
        Assert.Empty((await manager.Client.GetJsonAsync("/api/jobs")).EnumerateArray());
    }

    [Fact]
    public async Task Jobs_of_another_organization_are_invisible()
    {
        var mine = await AdminAsync();
        var theirs = await AdminAsync();
        var id = (await CreateAsync(theirs.Client)).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NotFound, (await mine.Client.GetAsync($"/api/jobs/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mine.Client.PutAsync($"/api/jobs/{id}", NewJob())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mine.Client.PostAsync($"/api/jobs/{id}/status", new { status = "Open" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mine.Client.PutAsync($"/api/jobs/{id}/access", new { userIds = Array.Empty<Guid>() })).StatusCode);
        Assert.DoesNotContain(id, (await mine.Client.GetJsonAsync("/api/jobs")).EnumerateArray().Select(j => j.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task The_list_filters_by_status_and_search_text()
    {
        var admin = await AdminAsync();
        await CreateAsync(admin.Client, NewJob("Senior accountant"));
        var driver = await CreateAsync(admin.Client, NewJob("Truck driver"));
        await admin.Client.PostAsync($"/api/jobs/{driver.GetProperty("id").GetGuid()}/status", new { status = "Open" });

        static IEnumerable<string?> Titles(JsonElement list) => list.EnumerateArray().Select(j => j.GetProperty("title").GetString());
        Assert.Equal(["Truck driver"], Titles(await admin.Client.GetJsonAsync("/api/jobs?status=Open")));
        Assert.Equal(["Senior accountant"], Titles(await admin.Client.GetJsonAsync("/api/jobs?q=ACCOUNT")));
        Assert.Equal(["Truck driver"], Titles(await admin.Client.GetJsonAsync($"/api/jobs?q={Uri.EscapeDataString(driver.GetProperty("code").GetString()!)}")));
        Assert.Empty(Titles(await admin.Client.GetJsonAsync("/api/jobs?q=%25")));
    }

    private static async Task<List<Guid>> AssignedAsync(TestClient client, Guid job) =>
        (await client.GetJsonAsync($"/api/jobs/{job}/access")).GetProperty("assigned").EnumerateArray().Select(a => a.GetGuid()).ToList();

    [Fact]
    public async Task Access_ends_when_a_hiring_manager_is_deactivated_or_changes_role()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var alice = await _api.CreateUserAsync(org, Roles.HiringManager);
        var bob = await _api.CreateUserAsync(org, Roles.HiringManager);
        var job = (await CreateAsync(admin.Client)).GetProperty("id").GetGuid();
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/jobs/{job}/access", new { userIds = new[] { alice.Id, bob.Id } }), HttpStatusCode.NoContent);

        // Alice becomes a Recruiter and later a Hiring manager again: the old grant does not come back.
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/users/{alice.Id}/role", new { role = Roles.Recruiter }), HttpStatusCode.NoContent);
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/users/{alice.Id}/role", new { role = Roles.HiringManager }), HttpStatusCode.NoContent);
        // Bob is deactivated, then reactivated.
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/users/{bob.Id}/deactivate"), HttpStatusCode.NoContent);
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/users/{bob.Id}/activate"), HttpStatusCode.NoContent);

        Assert.Empty(await AssignedAsync(admin.Client, job));
        var revoked = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking()
            .Where(a => a.Action == AuditActions.JobAccessRevoked && (a.EntityId == alice.Id.ToString() || a.EntityId == bob.Id.ToString())).CountAsync());
        Assert.Equal(2, revoked);
    }

    [Fact]
    public async Task A_grant_to_someone_no_longer_eligible_is_shown_and_can_be_removed()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var job = (await CreateAsync(admin.Client)).GetProperty("id").GetGuid();
        // A leftover row (e.g. from before grants were cleaned up) for a user who is not a Hiring manager.
        await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<TalentReservoir.Application.Abstractions.ITenantContext>().SetTenant(org);
            var db = sp.GetRequiredService<AppDbContext>();
            db.UserJobAccess.Add(new UserJobAccess { UserId = recruiter.Id, JobId = job, GrantedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });

        var access = await admin.Client.GetJsonAsync($"/api/jobs/{job}/access");
        Assert.Equal([recruiter.Id], access.GetProperty("ineligible").EnumerateArray().Select(u => u.GetProperty("id").GetGuid()));
        // Keeping them is refused only for new grants; removing them works.
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/jobs/{job}/access", new { userIds = Array.Empty<Guid>() }), HttpStatusCode.NoContent);
        Assert.Empty(await AssignedAsync(admin.Client, job));
    }

    [Fact]
    public async Task Grants_never_cross_organizations()
    {
        var admin = await AdminAsync();
        var otherOrgManager = await _api.CreateUserAsync(await _api.CreateOrgAsync(), Roles.HiringManager);
        var job = (await CreateAsync(admin.Client)).GetProperty("id").GetGuid();
        var resp = await admin.Client.PutAsync($"/api/jobs/{job}/access", new { userIds = new[] { otherOrgManager.Id } });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        // The database refuses it too (composite foreign keys), even if code tried.
        var other = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == otherOrgManager.Id).Select(u => u.OrgId).SingleAsync());
        await Assert.ThrowsAsync<DbUpdateException>(() => _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<TalentReservoir.Application.Abstractions.ITenantContext>().SetTenant(other);
            var db = sp.GetRequiredService<AppDbContext>();
            db.UserJobAccess.Add(new UserJobAccess { UserId = otherOrgManager.Id, JobId = job, GrantedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task Hiring_managers_cannot_use_staff_actions()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        var job = (await CreateAsync(admin.Client)).GetProperty("id").GetGuid();
        await admin.Client.PutAsync($"/api/jobs/{job}/access", new { userIds = new[] { manager.Id } });

        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PutAsync($"/api/jobs/{job}/rubric", new { baseVersion = 1, rubric = new { criteria = Array.Empty<object>(), knockout = Array.Empty<string>() } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PostAsync($"/api/jobs/{job}/status", new { status = "Open" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PostAsync("/api/jobs/match-subject", new { subject = "JOB-2026-0001" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PutAsync($"/api/jobs/{job}/access", new { userIds = Array.Empty<Guid>() })).StatusCode);
    }

    [Fact]
    public async Task Oversized_requests_are_refused()
    {
        var admin = await AdminAsync();
        // A body with a declared length (as browsers send) is refused before it is read.
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/jobs", UriKind.Relative))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { title = "x", descriptionMd = new string('a', 300_000) }), System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("X-XSRF-TOKEN", await admin.Client.AntiforgeryTokenAsync());
        var resp = await admin.Client.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
        Assert.Equal("too_large", await TestClient.ProblemCodeAsync(resp));
    }

    [Fact]
    public async Task Closing_a_job_that_opened_early_with_a_future_start_date_works()
    {
        var admin = await AdminAsync();
        var start = DateTimeOffset.UtcNow.Date.AddDays(7);
        var id = (await CreateAsync(admin.Client, NewJob(opensAt: new DateTimeOffset(start, TimeSpan.Zero)))).GetProperty("id").GetGuid();
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/jobs/{id}/status", new { status = "Open" }), HttpStatusCode.OK);
        var closed = await admin.Client.PostAsync($"/api/jobs/{id}/status", new { status = "Closed" });
        await TestClient.EnsureAsync(closed, HttpStatusCode.OK);
        var body = await closed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(body.GetProperty("opensAt").GetDateTimeOffset(), body.GetProperty("closesAt").GetDateTimeOffset());
    }

    public void Dispose() => _api.Dispose();
}
