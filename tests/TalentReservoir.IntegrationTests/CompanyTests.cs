using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>ADR 0026: companies inside the group, their Job ID prefixes and numbering.</summary>
[Collection(PostgresGroup.Name)]
public sealed class CompanyTests(PostgresFixture pg) : IDisposable
{
    private readonly TestApi _api = new(pg);
    private static readonly int Year = DateTimeOffset.UtcNow.Year;

    private static async Task<JsonElement> CompanyAsync(TestClient admin, string name, string prefix, object? extra = null)
    {
        var resp = await admin.PostAsync("/api/admin/companies", new { name, jobCodePrefix = prefix, careersEmail = $"jobs@{prefix.ToLowerInvariant()}.example" });
        await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> JobAsync(TestClient client, string title, string? companyId = null)
    {
        var resp = await client.PostAsync("/api/jobs", new { title, legacy = false, companyId });
        await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Admins_manage_companies_with_unique_names_and_prefixes_and_others_may_only_list_them()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var acme = await CompanyAsync(admin.Client, "Acme Trading", "ACME");

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/companies", new { name = "Group", jobCodePrefix = "JOB" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/companies", new { name = "Other", jobCodePrefix = "ACME" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/companies", new { name = "Acme Trading", jobCodePrefix = "ACT" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/companies", new { name = "Lower", jobCodePrefix = "low" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/companies", new { name = "Colour", jobCodePrefix = "COL", primaryColor = "red" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync("/api/admin/companies", new { name = "R", jobCodePrefix = "RR" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/companies")).StatusCode);

        var listed = Assert.Single((await recruiter.Client.GetJsonAsync("/api/companies")).EnumerateArray());
        Assert.Equal(("Acme Trading", "ACME"), (listed.GetProperty("name").GetString(), listed.GetProperty("jobCodePrefix").GetString()));
        Assert.False(listed.TryGetProperty("careersEmail", out _)); // the list for everyone carries no settings

        var id = acme.GetProperty("id").GetString();
        var put = await admin.Client.PutAsync($"/api/admin/companies/{id}", new { name = "Acme Trading Co", jobCodePrefix = "ACME", primaryColor = "#aa0000", archived = false });
        await TestClient.EnsureAsync(put, HttpStatusCode.OK);
        Assert.Equal("#AA0000", (await put.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("primaryColor").GetString());
        Assert.True(await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().AuditLog.AnyAsync(a => a.OrgId == org && a.Action == AuditActions.CompanyUpdated)));

        // The group may not take a company's prefix either.
        var org2 = await admin.Client.GetJsonAsync("/api/admin/organization");
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(org2.GetProperty("settings").GetRawText())!;
        settings["jobCodePrefix"] = JsonSerializer.SerializeToElement("ACME");
        var taken = await admin.Client.PutAsync("/api/admin/organization", new { name = "Org", settings });
        Assert.Equal(HttpStatusCode.BadRequest, taken.StatusCode);
        Assert.Equal(["settings.jobCodePrefix"], (await taken.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").EnumerateObject().Select(e => e.Name));
        settings["jobCodePrefix"] = JsonSerializer.SerializeToElement("GRP");
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/organization", new { name = "Org", settings }), HttpStatusCode.NoContent);

        // Another organization sees none of it, and can reuse the prefix.
        var other = await _api.CreateUserAsync(await _api.CreateOrgAsync(), Roles.Admin);
        Assert.Empty((await other.Client.GetJsonAsync("/api/companies")).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PutAsync($"/api/admin/companies/{id}", new { name = "X", jobCodePrefix = "XX" })).StatusCode);
        await CompanyAsync(other.Client, "Acme Trading", "ACME");
    }

    [Fact]
    public async Task Each_prefix_numbers_its_own_jobs_and_the_job_carries_its_companys_careers_email()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var acme = (await CompanyAsync(admin.Client, "Acme Trading", "ACME")).GetProperty("id").GetString()!;
        var beta = (await CompanyAsync(admin.Client, "Beta Foods", "BETA")).GetProperty("id").GetString()!;

        var g1 = await JobAsync(admin.Client, "Group job");
        var a1 = await JobAsync(admin.Client, "Acme job", acme);
        var a2 = await JobAsync(admin.Client, "Acme job 2", acme);
        var b1 = await JobAsync(admin.Client, "Beta job", beta);
        Assert.Equal(
            [JobCode.Format("JOB", Year, 1), JobCode.Format("ACME", Year, 1), JobCode.Format("ACME", Year, 2), JobCode.Format("BETA", Year, 1)],
            new[] { g1, a1, a2, b1 }.Select(j => j.GetProperty("code").GetString()));
        Assert.Equal("jobs@acme.example", a1.GetProperty("careersEmail").GetString());
        Assert.Equal("Acme Trading", a1.GetProperty("companyName").GetString());
        Assert.Equal(JsonValueKind.Null, g1.GetProperty("companyId").ValueKind);

        // The list filters by company, or by group-wide jobs only.
        Assert.Equal(2, (await admin.Client.GetJsonAsync($"/api/jobs?company={acme}")).GetArrayLength());
        var group = Assert.Single((await admin.Client.GetJsonAsync("/api/jobs?company=group")).EnumerateArray());
        Assert.Equal("Group job", group.GetProperty("title").GetString());
        Assert.Equal("Beta Foods", (await admin.Client.GetJsonAsync($"/api/jobs?company={beta}"))[0].GetProperty("companyName").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.GetAsync("/api/jobs?company=acme")).StatusCode);

        // An archived company, or another org's, takes no new jobs. Its jobs keep it from being deleted.
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/companies/{beta}", new { name = "Beta Foods", jobCodePrefix = "BETA", archived = true }), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/jobs", new { title = "Late", legacy = false, companyId = beta })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.DeleteAsync($"/api/admin/companies/{beta}")).StatusCode);
        var other = await _api.CreateUserAsync(await _api.CreateOrgAsync(), Roles.Admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await other.Client.PostAsync("/api/jobs", new { title = "Theirs", legacy = false, companyId = acme })).StatusCode);
    }

    [Fact]
    public async Task Codes_match_by_their_prefix_and_a_wrong_prefix_only_when_one_open_job_has_the_number()
    {
        var admin = await _api.CreateUserAsync(await _api.CreateOrgAsync(), Roles.Admin);
        var acme = (await CompanyAsync(admin.Client, "Acme Trading", "ACME")).GetProperty("id").GetString()!;
        await CompanyAsync(admin.Client, "Beta Foods", "BETA"); // no jobs: its number 1 does not exist
        var group = await JobAsync(admin.Client, "Group job");
        var company = await JobAsync(admin.Client, "Acme job", acme);
        string Code(JsonElement j) => j.GetProperty("code").GetString()!;
        Guid Id(JsonElement j) => j.GetProperty("id").GetGuid();
        async Task<List<JsonElement>> MatchAsync(string subject) =>
            (await admin.Client.PostJsonAsync("/api/jobs/match-subject", new { subject })).EnumerateArray().ToList();

        // Same year and number, different prefixes: each code finds its own job.
        var both = await MatchAsync($"{Code(group)} and {Code(company)}");
        Assert.Equal([Id(group), Id(company)], both.Select(m => m.GetProperty("jobId").GetGuid()));
        Assert.All(both, m => Assert.Equal("Exact", m.GetProperty("match").GetString()));

        // The wrong company's prefix with both jobs open is ambiguous: no match. With one of them open, that one.
        foreach (var j in new[] { group, company })
            await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/jobs/{Id(j)}/status", new { status = "Open" }), HttpStatusCode.OK);
        var typo = $"BETA-{Year}-0001";
        Assert.Empty(await MatchAsync($"Application {typo}"));
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/jobs/{Id(group)}/status", new { status = "Closed" }), HttpStatusCode.OK);
        var probable = Assert.Single(await MatchAsync($"Application {typo}"));
        Assert.Equal(("Probable", Id(company)), (probable.GetProperty("match").GetString(), probable.GetProperty("jobId").GetGuid()));
    }

    [Fact]
    public async Task A_prefix_stays_with_whoever_issued_job_ids_under_it_and_numbering_never_reuses_a_number()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await JobAsync(admin.Client, "Old group job"); // JOB-…-0001
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>((await admin.Client.GetJsonAsync("/api/admin/organization")).GetProperty("settings").GetRawText())!;
        settings["jobCodePrefix"] = JsonSerializer.SerializeToElement("GRP");
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/organization", new { name = "Org", settings }), HttpStatusCode.NoContent);

        // The group's old prefix can't go to a company: JOB-…-0001 must keep naming the group's job.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/companies", new { name = "Acme", jobCodePrefix = "JOB" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/companies", new { name = "Acme", jobCodePrefix = "AB\n" })).StatusCode);

        // Going back to the old prefix continues after the highest number issued under it, even without a counter row.
        await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().JobCodeSequences.IgnoreQueryFilters().Where(s => s.OrgId == org).ExecuteDeleteAsync());
        settings["jobCodePrefix"] = JsonSerializer.SerializeToElement("JOB");
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/organization", new { name = "Org", settings }), HttpStatusCode.NoContent);
        Assert.Equal(JobCode.Format("JOB", Year, 2), (await JobAsync(admin.Client, "New group job")).GetProperty("code").GetString());
    }

    public void Dispose() => _api.Dispose();
}
