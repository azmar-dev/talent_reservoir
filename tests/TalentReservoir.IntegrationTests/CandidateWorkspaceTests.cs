using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Demo;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

#pragma warning disable CA1861 // inline arrays are the test data

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 8 candidate screens' API (doc 08, doc 06 §6, ADR 0014): profile, CV PDF, applications, emails, notes,
/// activity, edits that survive re-extraction, stages and HiringManager suggestions, the unassigned inbox, manual
/// applications, job applicants and the dashboard. Data comes from the synthetic demo seeder.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class CandidateWorkspaceTests : IDisposable
{
    private readonly TestApi _api;
    private readonly MemoryObjectStore _store = new();

    public CandidateWorkspaceTests(PostgresFixture pg) => _api = new TestApi(pg, services: s =>
    {
        s.AddThreatPipeline(PipelineSettings.Default);
        s.RemoveAll<IObjectStore>();
        s.AddSingleton<IObjectStore>(_store);
    });

    public void Dispose() => _api.Dispose();

    private Task<T> InOrgAsync<T>(Guid org, Func<AppDbContext, IServiceProvider, Task<T>> action) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return action(sp.GetRequiredService<AppDbContext>(), sp);
    });

    private sealed record World(Guid Org, List<Guid> Jobs, SignedInUser Admin, SignedInUser Recruiter, SignedInUser Manager);

    /// <summary>A seeded org; the HiringManager is assigned the first demo job.</summary>
    private async Task<World> WorldAsync(int count = 24)
    {
        var org = await _api.CreateOrgAsync();
        Assert.True(await InOrgAsync(org, (_, sp) => ActivatorUtilities.CreateInstance<DemoSeeder>(sp).SeedAsync(count, seed: 11, default)));
        var jobs = await InOrgAsync(org, (db, _) => db.Jobs.OrderBy(j => j.CodeSeq).Select(j => j.Id).ToListAsync());
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        await InOrgAsync(org, async (db, _) =>
        {
            db.UserJobAccess.Add(new UserJobAccess { UserId = manager.Id, JobId = jobs[0], GrantedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });
        return new World(org, jobs, admin, recruiter, manager);
    }

    private Task<JobApplication> ApplicationAsync(Guid org, Func<IQueryable<JobApplication>, IQueryable<JobApplication>> where) =>
        InOrgAsync(org, (db, _) => where(db.Applications.AsNoTracking()).OrderBy(a => a.Id).FirstAsync());

    // ---- seeding ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_demo_seeder_builds_synthetic_candidates_once()
    {
        var w = await WorldAsync(12);
        var (candidates, profiles, unassigned, scoring) = await InOrgAsync(w.Org, async (db, _) => (
            await db.Candidates.CountAsync(),
            await db.CandidateSkills.Select(s => s.CandidateId).Distinct().CountAsync(),
            await db.Applications.CountAsync(a => a.JobId == null),
            await db.PipelineJobs.CountAsync(j => j.Kind == PipelineKinds.ApplicationScore)));
        Assert.Equal(12, candidates);
        Assert.Equal(12, profiles); // ProfileBuilder ran on the synthetic extraction
        Assert.Equal(12 - unassigned, scoring);
        Assert.False(await InOrgAsync(w.Org, (_, sp) => ActivatorUtilities.CreateInstance<DemoSeeder>(sp).SeedAsync(5, 1, default)));

        var pdf = DemoSeeder.Pdf(["Line (one)", "Ünïcode → ascii"]);
        var text = Encoding.ASCII.GetString(pdf);
        Assert.StartsWith("%PDF-1.4", text, StringComparison.Ordinal);
        Assert.EndsWith("%%EOF\n", text, StringComparison.Ordinal);
        Assert.Contains("(Line \\(one\\)) Tj", text, StringComparison.Ordinal);
        var xref = int.Parse(text[(text.LastIndexOf("startxref\n", StringComparison.Ordinal) + 10)..].Split('\n')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith("xref", text[xref..], StringComparison.Ordinal);
    }

    // ---- profile and access -------------------------------------------------------------------------------

    [Fact]
    public async Task Staff_see_every_candidate_and_a_hiring_manager_only_applicants_to_their_jobs()
    {
        var w = await WorldAsync();
        var mine = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == w.Jobs[0]));
        var other = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == null));

        var detail = await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{other.CandidateId}");
        Assert.True(detail.GetProperty("canEdit").GetBoolean());
        Assert.NotEmpty(detail.GetProperty("skills").EnumerateArray());
        Assert.NotEmpty(detail.GetProperty("experience").EnumerateArray());
        Assert.Equal("Email", detail.GetProperty("contacts")[0].GetProperty("kind").GetString());
        Assert.Equal("Available", detail.GetProperty("documents")[0].GetProperty("file").GetString());
        Assert.True(detail.GetProperty("documents")[0].GetProperty("isPrimary").GetBoolean());

        var seen = await w.Manager.Client.GetJsonAsync($"/api/candidates/{mine.CandidateId}");
        Assert.False(seen.GetProperty("canEdit").GetBoolean());
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("generalQualityScore").ValueKind);
        var apps = await w.Manager.Client.GetJsonAsync($"/api/candidates/{mine.CandidateId}/applications");
        Assert.All(apps.EnumerateArray(), a => Assert.Equal(w.Jobs[0], a.GetProperty("jobId").GetGuid()));
        Assert.NotEmpty((await w.Manager.Client.GetJsonAsync($"/api/candidates/{mine.CandidateId}/emails")).EnumerateArray());

        // Candidate-wide history stays with staff: the manager sees only their jobs' deliveries and no tags.
        await InOrgAsync(w.Org, async (db, _) =>
        {
            var c = await db.Candidates.SingleAsync(x => x.Id == mine.CandidateId);
            c.Tags = ["salary-high"];
            c.TimesReceived = 7;
            c.FirstSeenAt = new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero);
            return await db.SaveChangesAsync();
        });
        seen = await w.Manager.Client.GetJsonAsync($"/api/candidates/{mine.CandidateId}");
        Assert.Empty(seen.GetProperty("tags").EnumerateArray());
        var deliveries = await InOrgAsync(w.Org, (db, _) => db.Applications.Where(a => a.CandidateId == mine.CandidateId && a.JobId == w.Jobs[0])
            .Join(db.ApplicationMessages, a => a.Id, m => m.ApplicationId, (a, m) => m.MessageId).Distinct().CountAsync());
        Assert.Equal(deliveries, seen.GetProperty("timesReceived").GetInt32());
        Assert.True(seen.GetProperty("firstSeenAt").GetDateTimeOffset().Year > 2019);
        var staffView = await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{mine.CandidateId}");
        Assert.Equal("salary-high", staffView.GetProperty("tags")[0].GetString());
        Assert.Equal(7, staffView.GetProperty("timesReceived").GetInt32());

        foreach (var path in new[] { "", "/applications", "/emails", "/notes", $"/documents/{other.DocumentId}/pdf" })
            Assert.Equal(HttpStatusCode.NotFound, (await w.Manager.Client.GetAsync($"/api/candidates/{other.CandidateId}{path}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Manager.Client.GetAsync($"/api/candidates/{mine.CandidateId}/activity")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Manager.Client.PutAsync($"/api/candidates/{mine.CandidateId}", new { status = "Active" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Recruiter.Client.GetAsync($"/api/candidates/{Guid.NewGuid()}")).StatusCode);

        // Another org's candidate does not exist for this one (tenant filter).
        var stranger = await WorldAsync(3);
        var theirs = await ApplicationAsync(stranger.Org, q => q);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Admin.Client.GetAsync($"/api/candidates/{theirs.CandidateId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Admin.Client.GetAsync($"/api/candidates/{theirs.CandidateId}/documents/{theirs.DocumentId}/pdf")).StatusCode);
    }

    [Fact]
    public async Task The_cv_is_the_sanitized_pdf_served_as_a_sandboxed_attachment_and_audited()
    {
        var w = await WorldAsync(6);
        var app = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == w.Jobs[0]));
        var resp = await w.Manager.Client.GetAsync($"/api/candidates/{app.CandidateId}/documents/{app.DocumentId}/pdf");
        await TestClient.EnsureAsync(resp, HttpStatusCode.OK);
        Assert.Equal("application/pdf", resp.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", resp.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Contains("sandbox", resp.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(await resp.Content.ReadAsByteArrayAsync())[..5], StringComparison.Ordinal);
        Assert.True(await InOrgAsync(w.Org, (db, _) => db.AuditLog.AnyAsync(e => e.Action == AuditActions.CvViewed && e.EntityId == app.CandidateId.ToString() && e.UserId == w.Manager.Id)));

        // A document of another candidate is not reachable through this one.
        var other = await ApplicationAsync(w.Org, q => q.Where(a => a.CandidateId != app.CandidateId));
        Assert.Equal(HttpStatusCode.NotFound, (await w.Admin.Client.GetAsync($"/api/candidates/{app.CandidateId}/documents/{other.DocumentId}/pdf")).StatusCode);

        // Purged by policy: the data stays, the file is gone (doc 03 §8).
        await InOrgAsync(w.Org, async (db, _) =>
        {
            var sha = await db.CvDocuments.Where(d => d.Id == app.DocumentId).Select(d => d.SanitizedPdfSha256).SingleAsync();
            return await db.StoredFiles.Where(f => f.Sha256 == sha).ExecuteUpdateAsync(u => u.SetProperty(f => f.Tier, StorageTier.Purged));
        });
        var gone = await w.Admin.Client.GetAsync($"/api/candidates/{app.CandidateId}/documents/{app.DocumentId}/pdf");
        Assert.Equal(HttpStatusCode.Gone, gone.StatusCode);
        Assert.Equal("file_purged", await TestClient.ProblemCodeAsync(gone));
        var detail = await w.Admin.Client.GetJsonAsync($"/api/candidates/{app.CandidateId}");
        Assert.Equal("Purged", detail.GetProperty("documents")[0].GetProperty("file").GetString());
    }

    // ---- edits ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Hand_edits_survive_re_extraction_until_reset_and_are_audited_without_values()
    {
        var w = await WorldAsync(4);
        var app = await ApplicationAsync(w.Org, q => q);
        var id = app.CandidateId;
        var before = await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{id}");
        var resp = await w.Recruiter.Client.PutAsync($"/api/candidates/{id}", new
        {
            fullName = before.GetProperty("fullName").GetString(), headline = "Edited headline", locationCity = "Elsewhere", locationCountry = "Demoland",
            yearsExperience = 4.25m, educationLevel = "Master", status = "DoNotContact", tags = new[] { " Referral ", "referral", "Night-Shift" },
        });
        await TestClient.EnsureAsync(resp, HttpStatusCode.OK);
        var edited = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new[] { "education_level", "headline", "location", "years_experience" }, edited.GetProperty("manualFields").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(4.3m, edited.GetProperty("yearsExperience").GetDecimal());
        Assert.Equal(new[] { "night-shift", "referral" }, edited.GetProperty("tags").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("DoNotContact", edited.GetProperty("status").GetString());

        await InOrgAsync(w.Org, (_, sp) => sp.GetRequiredService<ProfileBuilder>().RebuildAsync(id, default));
        var after = await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{id}");
        Assert.Equal("Edited headline", after.GetProperty("headline").GetString());
        Assert.Equal("Elsewhere", after.GetProperty("locationCity").GetString());

        await TestClient.EnsureAsync(await w.Recruiter.Client.PostAsync($"/api/candidates/{id}/fields/headline/reset"), HttpStatusCode.OK);
        await InOrgAsync(w.Org, (_, sp) => sp.GetRequiredService<ProfileBuilder>().RebuildAsync(id, default));
        Assert.Equal(before.GetProperty("headline").GetString(), (await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{id}")).GetProperty("headline").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Recruiter.Client.PostAsync($"/api/candidates/{id}/fields/nonsense/reset")).StatusCode);

        var audit = await InOrgAsync(w.Org, (db, _) => db.AuditLog.Where(e => e.Action == AuditActions.CandidateUpdated && e.EntityId == id.ToString()).Select(e => e.DetailsJson).ToListAsync());
        Assert.DoesNotContain(audit, d => d!.Contains("Edited headline", StringComparison.Ordinal) || d.Contains("Elsewhere", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.BadRequest, (await w.Recruiter.Client.PutAsync($"/api/candidates/{id}", new { status = "Nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Recruiter.Client.PutAsync($"/api/candidates/{id}", new { status = "Active", yearsExperience = 500 })).StatusCode);
    }

    [Fact]
    public async Task Skills_added_by_hand_are_manual_and_only_those_can_be_removed()
    {
        var w = await WorldAsync(3);
        var id = (await ApplicationAsync(w.Org, q => q)).CandidateId;
        var resp = await w.Recruiter.Client.PostAsync($"/api/candidates/{id}/skills", new { name = "  Forklift   Operation " });
        await TestClient.EnsureAsync(resp, HttpStatusCode.OK);
        var skill = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("skills").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Forklift Operation");
        Assert.Equal("Manual", skill.GetProperty("source").GetString());
        await InOrgAsync(w.Org, (_, sp) => sp.GetRequiredService<ProfileBuilder>().RebuildAsync(id, default));
        var kept = await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{id}");
        Assert.Contains(kept.GetProperty("skills").EnumerateArray(), s => s.GetProperty("name").GetString() == "Forklift Operation");

        var ai = kept.GetProperty("skills").EnumerateArray().First(s => s.GetProperty("source").GetString() == "Llm");
        Assert.Equal(HttpStatusCode.Conflict, (await w.Recruiter.Client.DeleteAsync($"/api/candidates/{id}/skills/{ai.GetProperty("skillId").GetGuid()}")).StatusCode);
        await TestClient.EnsureAsync(await w.Recruiter.Client.DeleteAsync($"/api/candidates/{id}/skills/{skill.GetProperty("skillId").GetGuid()}"), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Recruiter.Client.PostAsync($"/api/candidates/{id}/skills", new { name = "   " })).StatusCode);
    }

    // ---- notes ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Notes_are_added_by_anyone_who_sees_the_candidate_and_deleted_by_their_author_or_an_admin()
    {
        var w = await WorldAsync(6);
        var id = (await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == w.Jobs[0]))).CandidateId;
        var resp = await w.Manager.Client.PostAsync($"/api/candidates/{id}/notes", new { body = "Strong portfolio; follow up." });
        await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
        var note = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var listed = (await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{id}/notes"))[0];
        Assert.False(listed.GetProperty("canDelete").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Recruiter.Client.DeleteAsync($"/api/candidates/{id}/notes/{note.GetProperty("id").GetGuid()}")).StatusCode);
        await TestClient.EnsureAsync(await w.Admin.Client.DeleteAsync($"/api/candidates/{id}/notes/{note.GetProperty("id").GetGuid()}"), HttpStatusCode.NoContent);

        var own = await (await w.Recruiter.Client.PostAsync($"/api/candidates/{id}/notes", new { body = "Mine" })).Content.ReadFromJsonAsync<JsonElement>();
        await TestClient.EnsureAsync(await w.Recruiter.Client.DeleteAsync($"/api/candidates/{id}/notes/{own.GetProperty("id").GetGuid()}"), HttpStatusCode.NoContent);
        Assert.Empty((await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{id}/notes")).EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Recruiter.Client.PostAsync($"/api/candidates/{id}/notes", new { body = new string('x', CandidateNote.MaxBodyLength + 1) })).StatusCode);
        var audit = await InOrgAsync(w.Org, (db, _) => db.AuditLog.Where(e => e.Action == AuditActions.CandidateNoteAdded).Select(e => e.DetailsJson).ToListAsync());
        Assert.DoesNotContain(audit, d => d!.Contains("portfolio", StringComparison.Ordinal));

        // A manager reads only their own notes: staff notes may be about other jobs.
        await TestClient.EnsureAsync(await w.Recruiter.Client.PostAsync($"/api/candidates/{id}/notes", new { body = "Declined for another job." }), HttpStatusCode.Created);
        await TestClient.EnsureAsync(await w.Manager.Client.PostAsync($"/api/candidates/{id}/notes", new { body = "Good interview." }), HttpStatusCode.Created);
        var managerNotes = await w.Manager.Client.GetJsonAsync($"/api/candidates/{id}/notes");
        Assert.Equal("Good interview.", Assert.Single(managerNotes.EnumerateArray()).GetProperty("body").GetString());
        Assert.Equal(2, (await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{id}/notes")).GetArrayLength());

        var activity = await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{id}/activity");
        Assert.Contains(activity.EnumerateArray(), a => a.GetProperty("action").GetString() == AuditActions.CandidateNoteDeleted);
    }

    // ---- stages --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_hiring_manager_suggests_a_stage_and_a_recruiter_settles_it()
    {
        var w = await WorldAsync(8);
        var app = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == w.Jobs[0] && a.Stage == ApplicationStage.New));
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Manager.Client.PostAsync($"/api/applications/{app.Id}/stage", new { stage = "Interview" })).StatusCode);
        await TestClient.EnsureAsync(await w.Manager.Client.PostAsync($"/api/applications/{app.Id}/suggestion", new { stage = "Interview" }), HttpStatusCode.NoContent);

        var listed = (await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{app.CandidateId}/applications")).EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == app.Id);
        Assert.Equal("Interview", listed.GetProperty("suggestedStage").GetString());
        Assert.False(string.IsNullOrEmpty(listed.GetProperty("suggestedBy").GetString()));
        var dashboard = await w.Recruiter.Client.GetJsonAsync("/api/dashboard");
        Assert.Equal(1, dashboard.GetProperty("openJobs").EnumerateArray().Single(j => j.GetProperty("id").GetGuid() == w.Jobs[0]).GetProperty("suggestions").GetInt32());

        await TestClient.EnsureAsync(await w.Recruiter.Client.PostAsync($"/api/applications/{app.Id}/stage", new { stage = "Interview" }), HttpStatusCode.NoContent);
        var settled = await ApplicationAsync(w.Org, q => q.Where(a => a.Id == app.Id));
        Assert.Equal(ApplicationStage.Interview, settled.Stage);
        Assert.Null(settled.SuggestedStage);

        var elsewhere = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId != null && a.JobId != w.Jobs[0]));
        Assert.Equal(HttpStatusCode.NotFound, (await w.Manager.Client.PostAsync($"/api/applications/{elsewhere.Id}/suggestion", new { stage = "Offer" })).StatusCode);
        var unassigned = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == null));
        Assert.Equal(HttpStatusCode.Conflict, (await w.Recruiter.Client.PostAsync($"/api/applications/{unassigned.Id}/stage", new { stage = "Offer" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Recruiter.Client.PostAsync($"/api/applications/{app.Id}/stage", new { stage = "interview" })).StatusCode);
    }

    // ---- inbox, assignment and manual applications --------------------------------------------------------

    [Fact]
    public async Task Assigning_an_unassigned_application_moves_it_to_the_job_and_queues_scoring()
    {
        var w = await WorldAsync();
        var inbox = (await w.Recruiter.Client.GetJsonAsync("/api/applications/unassigned")).GetProperty("rows");
        var count = await InOrgAsync(w.Org, (db, _) => db.Applications.CountAsync(a => a.JobId == null));
        Assert.Equal(count, inbox.GetArrayLength());
        Assert.Equal(count, (await w.Recruiter.Client.GetJsonAsync("/api/dashboard")).GetProperty("unassigned").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Manager.Client.GetAsync("/api/applications/unassigned")).StatusCode);

        var row = inbox[0];
        var id = row.GetProperty("applicationId").GetGuid();
        await TestClient.EnsureAsync(await w.Recruiter.Client.PostAsync($"/api/applications/{id}/assign", new { jobId = w.Jobs[1] }), HttpStatusCode.NoContent);
        var assigned = await ApplicationAsync(w.Org, q => q.Where(a => a.Id == id));
        Assert.Equal(w.Jobs[1], assigned.JobId);
        Assert.Equal(Attribution.Manual, assigned.Attribution);
        Assert.True(await InOrgAsync(w.Org, (db, _) => db.PipelineJobs.AnyAsync(j => j.Kind == PipelineKinds.ApplicationScore && j.EntityId == id)));
        Assert.Contains(w.Jobs[1], await InOrgAsync(w.Org, (db, _) => db.Candidates.Where(c => c.Id == assigned.CandidateId).Select(c => c.JobIds).SingleAsync()));
        Assert.Equal(HttpStatusCode.Conflict, (await w.Recruiter.Client.PostAsync($"/api/applications/{id}/assign", new { jobId = w.Jobs[2] })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Recruiter.Client.PostAsync($"/api/applications/{inbox[1].GetProperty("applicationId").GetGuid()}/assign", new { jobId = Guid.NewGuid() })).StatusCode);

        // An archived job takes no new applications.
        await InOrgAsync(w.Org, async (db, _) =>
        {
            (await db.Jobs.SingleAsync(j => j.Id == w.Jobs[2])).Status = JobStatus.Archived;
            return await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Conflict, (await w.Recruiter.Client.PostAsync($"/api/applications/{inbox[1].GetProperty("applicationId").GetGuid()}/assign", new { jobId = w.Jobs[2] })).StatusCode);

        // Two people assigning the same CV at once: one wins, the other gets 409, never 500.
        var race = inbox[2].GetProperty("applicationId").GetGuid();
        var results = await Task.WhenAll(
            w.Recruiter.Client.PostAsync($"/api/applications/{race}/assign", new { jobId = w.Jobs[0] }),
            w.Admin.Client.PostAsync($"/api/applications/{race}/assign", new { jobId = w.Jobs[1] }));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], results.Select(r => r.StatusCode).Order());
    }

    [Fact]
    public async Task The_unassigned_inbox_shows_filters_and_sorts_by_city_of_residence()
    {
        var w = await WorldAsync();
        // Two unassigned candidates get the same city (one in other casing), one a city with LIKE characters, one none.
        var ids = await InOrgAsync(w.Org, async (db, _) =>
        {
            var candidates = await db.Applications.Where(a => a.JobId == null).Select(a => a.CandidateId).Distinct().OrderBy(c => c).Take(4).ToListAsync();
            var rows = await db.Candidates.Where(c => candidates.Contains(c.Id)).ToListAsync();
            foreach (var c in rows) c.LocationCity = null;
            rows.Single(c => c.Id == candidates[0]).LocationCity = "Erbil";
            rows.Single(c => c.Id == candidates[1]).LocationCity = " erbil ";
            rows.Single(c => c.Id == candidates[2]).LocationCity = "50%_city";
            await db.SaveChangesAsync();
            return candidates;
        });

        var page = await w.Recruiter.Client.GetJsonAsync("/api/applications/unassigned");
        var erbil = page.GetProperty("cities").EnumerateArray().Single(c => c.GetProperty("name").GetString()!.Trim().Equals("erbil", StringComparison.OrdinalIgnoreCase));
        Assert.True(erbil.GetProperty("count").GetInt32() >= 2);
        Assert.Contains(page.GetProperty("rows").EnumerateArray(), r => r.GetProperty("city").GetString() == "Erbil");

        // Whole value, any casing; LIKE characters in a city are matched literally.
        var filtered = (await w.Recruiter.Client.GetJsonAsync("/api/applications/unassigned?city=ERBIL")).GetProperty("rows").EnumerateArray().ToList();
        Assert.NotEmpty(filtered);
        Assert.All(filtered, r => Assert.Contains(r.GetProperty("candidateId").GetGuid(), ids[..2]));
        Assert.Empty((await w.Recruiter.Client.GetJsonAsync("/api/applications/unassigned?city=Erb")).GetProperty("rows").EnumerateArray());
        Assert.Empty((await w.Recruiter.Client.GetJsonAsync("/api/applications/unassigned?city=50%25%25city")).GetProperty("rows").EnumerateArray());
        Assert.NotEmpty((await w.Recruiter.Client.GetJsonAsync("/api/applications/unassigned?city=50%25_city")).GetProperty("rows").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Recruiter.Client.GetAsync("/api/applications/unassigned?city=" + new string('x', 121))).StatusCode);

        // Sorted by city: cities A to Z, candidates without one last.
        var sorted = (await w.Recruiter.Client.GetJsonAsync("/api/applications/unassigned?sort=City&dir=Asc")).GetProperty("rows").EnumerateArray()
            .Select(r => r.GetProperty("city").GetString()).ToList();
        Assert.NotNull(sorted[0]);
        Assert.Null(sorted[^1]);
    }

    [Fact]
    public async Task The_same_cv_assigned_to_a_job_it_already_applied_to_becomes_one_application_with_both_emails()
    {
        var w = await WorldAsync(8);
        var existing = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == w.Jobs[0]));
        var unassignedId = await InOrgAsync(w.Org, async (db, _) =>
        {
            var message = new Domain.Mail.MailMessage
            {
                Id = Guid.CreateVersion7(), SourceId = existing.SourceId, ProviderMessageId = "again-" + Guid.NewGuid().ToString("N"), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-90),
                AttachmentCount = 1, CreatedAt = DateTimeOffset.UtcNow,
            };
            db.MailMessages.Add(message);
            var app = new JobApplication
            {
                Id = Guid.CreateVersion7(), CandidateId = existing.CandidateId, DocumentId = existing.DocumentId, MessageId = message.Id, SourceId = existing.SourceId,
                ReceivedAt = message.ReceivedAt, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            };
            db.Applications.Add(app);
            db.ApplicationMessages.Add(new ApplicationMessage { ApplicationId = app.Id, MessageId = message.Id, FromCandidate = true, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            return app.Id;
        });
        await TestClient.EnsureAsync(await w.Recruiter.Client.PostAsync($"/api/applications/{unassignedId}/assign", new { jobId = w.Jobs[0] }), HttpStatusCode.NoContent);
        var (apps, messages, received) = await InOrgAsync(w.Org, async (db, _) => (
            await db.Applications.CountAsync(a => a.CandidateId == existing.CandidateId && a.JobId == w.Jobs[0]),
            await db.ApplicationMessages.CountAsync(m => m.ApplicationId == existing.Id),
            await db.Applications.Where(a => a.Id == existing.Id).Select(a => a.ReceivedAt).SingleAsync()));
        Assert.Equal(1, apps);
        Assert.Equal(2, messages);
        Assert.True(received < DateTimeOffset.UtcNow.AddDays(-80)); // the earliest delivery
    }

    [Fact]
    public async Task A_candidate_is_added_to_a_job_by_hand_once()
    {
        var w = await WorldAsync(8);
        var app = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == w.Jobs[0]));
        var resp = await w.Recruiter.Client.PostAsync($"/api/candidates/{app.CandidateId}/applications", new { jobId = w.Jobs[2] });
        await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
        var row = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Manual", row.GetProperty("attribution").GetString());
        Assert.Equal(w.Jobs[2], row.GetProperty("jobId").GetGuid());
        Assert.Equal(1, row.GetProperty("messages").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await w.Recruiter.Client.PostAsync($"/api/candidates/{app.CandidateId}/applications", new { jobId = w.Jobs[2] })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Manager.Client.PostAsync($"/api/candidates/{app.CandidateId}/applications", new { jobId = w.Jobs[0] })).StatusCode);

        // A candidate whose CV sits unassigned: adding it to a job assigns that application instead of a second one.
        var unassigned = await ApplicationAsync(w.Org, q => q.Where(a => a.JobId == null));
        var added = await (await w.Recruiter.Client.PostAsync($"/api/candidates/{unassigned.CandidateId}/applications", new { jobId = w.Jobs[1] })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(unassigned.Id, added.GetProperty("id").GetGuid());
    }

    // ---- job applicants and dashboard ---------------------------------------------------------------------

    [Fact]
    public async Task Job_applicants_and_the_dashboard_follow_the_viewers_jobs()
    {
        var w = await WorldAsync();
        var expected = await InOrgAsync(w.Org, (db, _) => db.Applications.CountAsync(a => a.JobId == w.Jobs[0]));
        Assert.Equal(expected, (await w.Manager.Client.GetJsonAsync($"/api/jobs/{w.Jobs[0]}/applicants")).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await w.Manager.Client.GetAsync($"/api/jobs/{w.Jobs[1]}/applicants")).StatusCode);

        var hm = await w.Manager.Client.GetJsonAsync("/api/dashboard");
        Assert.Equal([w.Jobs[0]], hm.GetProperty("openJobs").EnumerateArray().Select(j => j.GetProperty("id").GetGuid()));
        Assert.Equal(JsonValueKind.Null, hm.GetProperty("unassigned").ValueKind);
        Assert.Equal(JsonValueKind.Null, hm.GetProperty("candidates").ValueKind);
        Assert.Equal(JsonValueKind.Null, hm.GetProperty("pipeline").ValueKind);
        Assert.True(hm.GetProperty("receivedWeek").GetInt32() <= expected);

        var admin = await w.Admin.Client.GetJsonAsync("/api/dashboard");
        Assert.Equal(3, admin.GetProperty("openJobs").GetArrayLength());
        Assert.Equal(24, admin.GetProperty("candidates").GetInt32());
        Assert.True(admin.GetProperty("receivedToday").GetInt32() >= 3);
        Assert.True(admin.GetProperty("pipeline").GetProperty("pending").GetInt32() > 0); // scoring queued by the seeder
        Assert.Equal(JsonValueKind.Null, (await w.Recruiter.Client.GetJsonAsync("/api/dashboard")).GetProperty("pipeline").ValueKind);
    }

    [Fact]
    public async Task Merging_moves_notes_to_the_surviving_candidate()
    {
        var w = await WorldAsync(4);
        var ids = await InOrgAsync(w.Org, (db, _) => db.Candidates.OrderBy(c => c.CodeSeq).Select(c => c.Id).Take(2).ToListAsync());
        await TestClient.EnsureAsync(await w.Recruiter.Client.PostAsync($"/api/candidates/{ids[0]}/notes", new { body = "Keep me" }), HttpStatusCode.Created);
        Assert.Equal(Infrastructure.Candidates.CandidateEditError.None,
            await InOrgAsync(w.Org, (_, sp) => sp.GetRequiredService<CandidateMergeService>().MergeAsync(ids[0], ids[1], w.Admin.Id, default)));
        Assert.Equal("Keep me", (await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{ids[1]}/notes"))[0].GetProperty("body").GetString());
        var merged = await w.Recruiter.Client.GetJsonAsync($"/api/candidates/{ids[0]}");
        Assert.Equal(ids[1], merged.GetProperty("mergedIntoId").GetGuid());
        Assert.False(merged.GetProperty("canEdit").GetBoolean());
    }

}
