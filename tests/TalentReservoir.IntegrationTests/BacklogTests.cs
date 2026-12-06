using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Backlog;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Backlog;
using TalentReservoir.Infrastructure.Demo;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 9 (doc 03 §7, ADR 0015): the backlog waits for an admin who has seen the estimate; clusters map to jobs and
/// teach aliases; AI attribution assigns confident answers and suggests the rest; bulk actions in the inbox.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class BacklogTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] AnyKey = ["anything"];
    private readonly TestApi _api;
    private readonly FakeLlm _llm = new();
    private readonly FakeBatchLlm _batch = new();

    public BacklogTests(PostgresFixture pg) => _api = new TestApi(pg, services: s =>
    {
        s.AddThreatPipeline(PipelineSettings.Default);
        s.RemoveAll<IObjectStore>();
        s.AddSingleton<IObjectStore>(new MemoryObjectStore());
        s.RemoveAll<ILlmProviderRouter>();
        s.AddSingleton<ILlmProviderRouter>(new Router(_llm));
        s.RemoveAll<ILlmProviderFactory>();
        s.AddSingleton<ILlmProviderFactory>(_batch);
    });

    public void Dispose() => _api.Dispose();

    private Task<T> InOrgAsync<T>(Guid org, Func<AppDbContext, IServiceProvider, Task<T>> action) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return action(sp.GetRequiredService<AppDbContext>(), sp);
    });

    /// <summary>Postgres keeps microseconds, .NET ticks: compare to the second.</summary>
    private static long Second(DateTimeOffset at) => at.ToUnixTimeSeconds();

    private Task<int?> SeedAsync(Guid org, int count) =>
        InOrgAsync(org, (_, sp) => ActivatorUtilities.CreateInstance<DemoSeeder>(sp).SeedBacklogAsync(count, seed: 7, default, Start));

    private static async Task<Guid> LegacyJobAsync(TestClient admin, string title, int fromMonth = 0, int toMonth = 13)
    {
        var resp = await admin.PostAsync("/api/jobs", new
        {
            title, department = "History", location = "Head office", employmentType = "FullTime", seniority = "Mid", descriptionMd = "Past role.",
            requirementsMd = "", legacy = true, opensAt = Start.AddMonths(fromMonth), closesAt = Start.AddMonths(toMonth), legacyAliases = Array.Empty<string>(),
        });
        await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task DrainAsync(string kind)
    {
        var runner = _api.Factory.Services.GetRequiredService<PipelineRunner>();
        for (var i = 0; i < 5_000 && await runner.RunNextAsync(kind, "test", default); i++) { }
    }

    // ---- the gate, the estimate, start and pause ----------------------------------------------------------

    [Fact]
    public async Task Backlog_mail_waits_for_an_admin_who_has_seen_the_estimate_while_live_mail_never_waits()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var (backlog, live) = await InOrgAsync(org, async (db, sp) =>
        {
            var provider = new LlmProviderConfig
            {
                Id = Guid.CreateVersion7(), Key = "gemini-test", Kind = LlmProviderKind.Gemini, BaseUrl = "https://llm.example.test", Model = "flash",
                Rpm = 60, Tpm = 1_000_000, CostInPer1M = 0.30m, CostOutPer1M = 2.50m,
            };
            db.LlmProviders.Add(provider);
            db.LlmRoutes.Add(new LlmRoute { Purpose = LlmPurpose.Extraction, ProviderId = provider.Id });
            var source = new MailSource { Id = Guid.CreateVersion7(), Name = "History", Address = "cv@example.test", Mode = MailSourceMode.Both, BackfillBefore = Start.AddYears(1) };
            db.MailSources.Add(source);
            var messages = Enumerable.Range(0, 12).Select(i => new MailMessage
            {
                Id = Guid.CreateVersion7(), SourceId = source.Id, ProviderMessageId = $"m{i}", ReceivedAt = Start.AddDays(i), Subject = "Accountant",
                IsBacklog = i < 10, AttachmentCount = 2, CreatedAt = DateTimeOffset.UtcNow,
            }).ToList();
            db.MailMessages.AddRange(messages);
            await db.SaveChangesAsync();
            var scheduler = sp.GetRequiredService<PipelineScheduler>();
            foreach (var m in messages)
                await scheduler.EnqueueAsync(PipelineKinds.MessageAttachments, m.Id, m.IsBacklog ? PipelinePriority.Backlog : PipelinePriority.Live, default);
            return (messages.Where(m => m.IsBacklog).Select(m => m.Id).ToList(), messages.Where(m => !m.IsBacklog).Select(m => m.Id).ToList());
        });

        var overview = await admin.Client.GetJsonAsync("/api/admin/backlog");
        Assert.Equal("NotStarted", overview.GetProperty("status").GetString());
        Assert.Equal((10, 10, 20), (overview.GetProperty("withCvs").GetInt32(), overview.GetProperty("waiting").GetInt32(), overview.GetProperty("cvsWaiting").GetInt32()));
        var extraction = overview.GetProperty("extraction");
        Assert.Equal(BacklogEstimate.Cost(20, 3_500, 1_200, 0.30m, 2.50m, batch: false), extraction.GetProperty("costUsd").GetDecimal());
        Assert.Equal(("gemini-test", "default", false), (extraction.GetProperty("provider").GetString(), extraction.GetProperty("basis").GetString(), extraction.GetProperty("batch").GetBoolean()));
        Assert.Equal(TimeSpan.FromSeconds(80), TimeSpan.Parse(overview.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/backlog")).StatusCode);

        // Batch mode halves the estimate.
        await InOrgAsync(org, async (db, _) => await db.LlmProviders.ExecuteUpdateAsync(s => s.SetProperty(p => p.UseBatchForBacklog, true)));
        extraction = (await admin.Client.GetJsonAsync("/api/admin/backlog")).GetProperty("extraction");
        Assert.Equal(BacklogEstimate.Cost(20, 3_500, 1_200, 0.30m, 2.50m, batch: true), extraction.GetProperty("costUsd").GetDecimal());
        Assert.True(extraction.GetProperty("batch").GetBoolean());

        // Not started: only the live messages are claimed.
        Assert.Empty(await ClaimOursAsync(backlog));
        Assert.Equal(live.Order(), (await ClaimOursAsync(live)).Order());

        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/backlog/start"), HttpStatusCode.NoContent);
        Assert.Equal("Running", (await admin.Client.GetJsonAsync("/api/admin/backlog")).GetProperty("status").GetString());
        Assert.Equal(3, (await ClaimOursAsync(backlog, max: 3)).Count);

        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/backlog/pause"), HttpStatusCode.NoContent);
        Assert.Empty(await ClaimOursAsync(backlog));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync("/api/admin/backlog/pause")).StatusCode);
        var actions = await InOrgAsync(org, (db, _) => db.AuditLog.Where(e => e.OrgId == org && e.Action.StartsWith("backlog.")).Select(e => e.Action).ToListAsync());
        Assert.Equal([AuditActions.BacklogPaused, AuditActions.BacklogStarted], actions.Order());
    }

    /// <summary>Claims message.attachments jobs and keeps those of the given messages (others' jobs are put back).</summary>
    private Task<List<Guid>> ClaimOursAsync(List<Guid> ours, int max = 1_000) => _api.InScopeAsync(async sp =>
    {
        var claimed = await sp.GetRequiredService<PipelineScheduler>().ClaimAsync(PipelineKinds.MessageAttachments, 1_000, "test", default);
        var mine = claimed.Where(c => ours.Contains(c.EntityId)).Take(max).ToList();
        var putBack = claimed.Select(c => c.Id).Except(mine.Select(c => c.Id)).ToList();
        var db = sp.GetRequiredService<AppDbContext>();
        await db.PipelineJobs.IgnoreQueryFilters().Where(j => putBack.Contains(j.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, PipelineJobStatus.Pending).SetProperty(j => j.LockedBy, (string?)null).SetProperty(j => j.Attempts, j => j.Attempts - 1));
        return mine.Select(c => c.EntityId).ToList();
    });

    // ---- clusters and mapping ------------------------------------------------------------------------------

    /// <summary>
    /// Doc 10 Phase 9 acceptance through the API: a synthetic backlog with 8 hidden jobs; an admin creates a legacy job
    /// per role and maps the top clusters (≥ 1 %) to them; ≥ 85 % of all historical applications end up on the right job.
    /// </summary>
    [Fact]
    public async Task Mapping_the_top_clusters_attributes_at_least_85_percent_and_teaches_aliases()
    {
        const int count = 400;
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        Assert.Equal(count, await SeedAsync(org, count));
        Assert.Null(await SeedAsync(org, count)); // once per org
        var truth = SyntheticBacklog.Generate(count, Start, seed: 7).ToDictionary(e => (e.Subject, Second(e.ReceivedAt)), e => e.Job);
        var jobs = new List<Guid>();
        foreach (var (title, _, from, to) in SyntheticBacklog.Jobs) jobs.Add(await LegacyJobAsync(admin.Client, title + " (legacy)", from, to + 1));

        var clusters = await admin.Client.GetJsonAsync("/api/admin/backlog/clusters");
        var top = clusters.EnumerateArray().Where(c => c.GetProperty("emails").GetInt32() >= count / 100).ToList();
        Assert.InRange(top.Count, 8, 30);
        Assert.DoesNotContain(clusters.EnumerateArray(), c => c.GetProperty("label").GetString()!.Length == 0);

        // The admin reads each label and picks the job; here the hidden truth stands in for the admin's judgement.
        var messages = await InOrgAsync(org, (db, _) => db.MailMessages.Where(m => m.IsBacklog).Select(m => new { m.SubjectKey, m.Subject, m.ReceivedAt }).ToListAsync());
        foreach (var cluster in top)
        {
            var keys = cluster.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("key").GetString()!).ToList();
            var job = messages.Where(m => keys.Contains(m.SubjectKey!)).Select(m => truth[(m.Subject!, Second(m.ReceivedAt))]).Where(j => j >= 0)
                .GroupBy(j => j).OrderByDescending(g => g.Count()).First().Key;
            var mapped = await admin.Client.PostJsonAsync("/api/admin/backlog/map", new { keys, jobId = jobs[job] });
            Assert.Equal(cluster.GetProperty("emails").GetInt32(), mapped.GetProperty("applications").GetInt32());
        }

        var results = await InOrgAsync(org, (db, _) => db.Applications
            .Join(db.MailMessages, a => a.MessageId, m => m.Id, (a, m) => new { a.JobId, a.Attribution, m.Subject, m.ReceivedAt }).ToListAsync());
        var correct = results.Count(r => r.JobId is { } j && truth[(r.Subject!, Second(r.ReceivedAt))] is var t && t >= 0 && jobs[t] == j);
        Assert.True(correct >= count * 0.85, $"{correct} of {count} attributed correctly.");
        Assert.All(results.Where(r => r.JobId is not null), r => Assert.Equal(Attribution.Manual, r.Attribution));
        var overview = await admin.Client.GetJsonAsync("/api/admin/backlog");
        Assert.Equal(results.Count(r => r.JobId is not null), overview.GetProperty("attributed").GetInt32());

        // The mapped subjects became aliases: the same subject arriving later is attributed on arrival.
        var aliases = await InOrgAsync(org, (_, sp) => sp.GetRequiredService<LegacyAliasMatcher>().LoadAsync(default));
        var firstKey = top[0].GetProperty("members")[0].GetProperty("key").GetString()!;
        Assert.True(aliases.ContainsKey(firstKey));
        Assert.Contains(firstKey, await InOrgAsync(org, (db, _) => db.Jobs.Where(j => j.Id == aliases[firstKey]).Select(j => j.LegacyAliases).SingleAsync()));

        // Mapped clusters are gone from the list; a draft job is refused.
        Assert.DoesNotContain((await admin.Client.GetJsonAsync("/api/admin/backlog/clusters")).EnumerateArray(), c => c.GetProperty("id").GetString() == top[0].GetProperty("id").GetString());
        var draft = (await (await admin.Client.PostAsync("/api/jobs", new { title = "Draft", department = "X", location = "Y", employmentType = "FullTime", seniority = "Mid", descriptionMd = "", requirementsMd = "" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync("/api/admin/backlog/map", new { keys = AnyKey, jobId = draft })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/backlog/map", new { keys = Array.Empty<string>(), jobId = jobs[0] })).StatusCode);
        Assert.Contains(await InOrgAsync(org, (db, _) => db.AuditLog.Where(e => e.OrgId == org).Select(e => e.Action).ToListAsync()), a => a == AuditActions.BacklogMapped);
    }

    // ---- AI attribution and the inbox ------------------------------------------------------------------------

    [Fact]
    public async Task Ai_attribution_assigns_confident_answers_suggests_the_rest_and_a_person_accepts_in_bulk()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        await SeedAsync(org, 60);
        var accountant = await LegacyJobAsync(admin.Client, "Accountant (legacy)");
        await LegacyJobAsync(admin.Client, "Sales Representative (legacy)");

        // Requested before the import runs: queued, but held.
        var queued = await admin.Client.PostJsonAsync("/api/admin/backlog/attribute");
        Assert.Equal(60, queued.GetProperty("applications").GetInt32());
        await DrainAsync(PipelineKinds.ApplicationAttribute);
        Assert.Empty(_llm.Requests);

        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/backlog/start"), HttpStatusCode.NoContent);
        await DrainAsync(PipelineKinds.ApplicationAttribute);
        Assert.Equal(60, _llm.Requests.Count(r => r.Purpose == LlmPurpose.Attribution));
        Assert.All(_llm.Requests, r => Assert.DoesNotContain("@", r.Input, StringComparison.Ordinal)); // no contact details (rule 3)

        var apps = await InOrgAsync(org, (db, _) => db.Applications.Join(db.MailMessages, a => a.MessageId, m => m.Id, (a, m) => new { a, m.Subject }).ToListAsync());
        var accounting = apps.Where(x => x.Subject!.Contains("ccount", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(accounting);
        Assert.All(accounting, x =>
        {
            Assert.Equal((accountant, Attribution.Inferred), (x.a.JobId, x.a.Attribution));
            Assert.Equal(0.92f, x.a.AttributionConfidence);
            Assert.Equal(("fake-model", ApplicationAttributeStage.Version), (x.a.AttributionModel, x.a.AttributionPromptVersion)); // rule 5
        });
        var suggested = apps.Where(x => x.a.JobId is null && x.a.SuggestedJobId is not null).ToList();
        Assert.NotEmpty(suggested);
        Assert.All(suggested, x => Assert.Equal("Weak match on dates only.", x.a.AttributionReason));

        // Asking again queues nothing: every application was tried.
        Assert.Equal(0, (await admin.Client.PostJsonAsync("/api/admin/backlog/attribute")).GetProperty("applications").GetInt32());

        // The inbox lists suggestions with the job's title; a person accepts some in bulk.
        var page = await admin.Client.GetJsonAsync("/api/applications/unassigned?filter=Suggested");
        Assert.Equal(suggested.Count, page.GetProperty("total").GetInt32());
        var row = page.GetProperty("rows")[0];
        Assert.Equal("Sales Representative (legacy)", row.GetProperty("suggestedJobTitle").GetString());
        Assert.True(row.GetProperty("backlog").GetBoolean());
        var pick = page.GetProperty("rows").EnumerateArray().Take(3).Select(r => r.GetProperty("applicationId").GetGuid()).ToList();
        var accepted = await admin.Client.PostJsonAsync("/api/applications/bulk-accept", new { applicationIds = pick });
        Assert.Equal(3, accepted.GetProperty("assigned").GetInt32());
        Assert.All(await InOrgAsync(org, (db, _) => db.Applications.Where(a => pick.Contains(a.Id)).ToListAsync()), a =>
        {
            Assert.Equal(Attribution.Manual, a.Attribution);
            Assert.Null(a.SuggestedJobId);
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PostAsync("/api/applications/bulk-accept", new { applicationIds = pick })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PostAsync("/api/admin/backlog/attribute")).StatusCode);
    }

    [Fact]
    public async Task In_batch_mode_backlog_requests_wait_for_the_batch_and_a_lost_answer_falls_back_to_a_direct_call()
    {
        const int count = LlmBatchProcessor.MinItems + 10;
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await SeedAsync(org, count);
        var accountant = await LegacyJobAsync(admin.Client, "Accountant (legacy)");
        await LegacyJobAsync(admin.Client, "Sales Representative (legacy)");
        await InOrgAsync(org, async (db, _) =>
        {
            var provider = new LlmProviderConfig
            {
                Id = Guid.CreateVersion7(), Key = "gemini-batch", Kind = LlmProviderKind.Gemini, BaseUrl = "https://llm.example.test", Model = "flash",
                Rpm = 60, Tpm = 1_000_000, UseBatchForBacklog = true, ApiKeyEncrypted = [1],
                DataPolicy = LlmProviderDataPolicy.NoTraining, // as the requests were redacted for (else they go direct, review M1)
            };
            db.LlmProviders.Add(provider);
            db.LlmRoutes.Add(new LlmRoute { Purpose = LlmPurpose.Attribution, ProviderId = provider.Id });
            return await db.SaveChangesAsync();
        });
        await admin.Client.PostJsonAsync("/api/admin/backlog/attribute");
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/backlog/start"), HttpStatusCode.NoContent);

        // The stage queues instead of calling, and waits.
        await DrainAsync(PipelineKinds.ApplicationAttribute);
        Assert.Empty(_llm.Requests);
        Assert.Equal(count, await InOrgAsync(org, (db, _) => db.LlmBatchItems.CountAsync(i => i.Status == LlmBatchItemStatus.Queued)));
        var processor = (Func<IServiceProvider, Task>)(sp => sp.GetRequiredService<LlmBatchProcessor>().RunAsync(default));
        await InOrgAsync(org, async (_, sp) => { await processor(sp); return 0; });
        Assert.Equal(count, _batch.Submitted.Count);
        Assert.All(_batch.Submitted, r => Assert.DoesNotContain("@", r.Request.Input, StringComparison.Ordinal)); // redacted as for a live call
        await InOrgAsync(org, async (_, sp) => { await processor(sp); return 0; }); // polled too soon: nothing changes
        Assert.Equal(count, await InOrgAsync(org, (db, _) => db.LlmBatchItems.CountAsync(i => i.Status == LlmBatchItemStatus.Submitted)));

        // Results in: the waiting jobs are woken, the answers applied, the lost one sent directly.
        _batch.Finished = true;
        await InOrgAsync(org, (db, _) => db.LlmBatches.ExecuteUpdateAsync(u => u.SetProperty(b => b.PolledAt, DateTimeOffset.UtcNow.AddHours(-1))));
        await InOrgAsync(org, async (_, sp) => { await processor(sp); return 0; });
        Assert.Equal("Done", await InOrgAsync(org, (db, _) => db.LlmBatches.Select(b => b.Status.ToString()).SingleAsync()));
        await DrainAsync(PipelineKinds.ApplicationAttribute);
        Assert.Single(_llm.Requests); // the lost answer
        var apps = await InOrgAsync(org, (db, _) => db.Applications.ToListAsync());
        Assert.All(apps, a => Assert.Equal(ApplicationAttributeStage.Version, a.AttributionPromptVersion));
        Assert.Equal(count - 1, apps.Count(a => a.AttributionModel == "fake-batch-model"));
        Assert.Contains(apps, a => a.JobId == accountant && a.Attribution == Attribution.Inferred);
        Assert.Empty(await InOrgAsync(org, (db, _) => db.LlmBatchItems.ToListAsync())); // consumed
        var usage = await InOrgAsync(org, (db, _) => db.LlmUsage.Where(u => u.ProviderKey == "gemini-batch").ToListAsync());
        Assert.Equal(count - 1, usage.Count);
        Assert.All(usage, u => Assert.True(u.Backlog && u.Valid && u.CostUsd == 0.15m));
    }

    [Fact]
    public async Task The_inbox_separates_backlog_from_live_mail_and_assigns_in_bulk()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        await InOrgAsync(org, (_, sp) => ActivatorUtilities.CreateInstance<DemoSeeder>(sp).SeedAsync(20, seed: 3, default));
        await SeedAsync(org, 30);
        var live = await InOrgAsync(org, (db, _) => db.Applications.CountAsync(a => a.JobId == null && !db.MailMessages.Any(m => m.Id == a.MessageId && m.IsBacklog)));

        Assert.Equal(30, (await recruiter.Client.GetJsonAsync("/api/applications/unassigned?filter=Backlog")).GetProperty("total").GetInt32());
        Assert.Equal(live, (await recruiter.Client.GetJsonAsync("/api/applications/unassigned?filter=Live")).GetProperty("total").GetInt32());
        var all = await recruiter.Client.GetJsonAsync("/api/applications/unassigned");
        Assert.Equal(30 + live, all.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await recruiter.Client.GetAsync("/api/applications/unassigned?filter=Everything")).StatusCode);
        Assert.Equal(10, (await recruiter.Client.GetJsonAsync("/api/applications/unassigned?filter=Backlog&offset=20")).GetProperty("rows").GetArrayLength());

        // Sorting: any column, either direction; names without a value come last.
        async Task<List<JsonElement>> RowsAsync(string query) =>
            [.. (await recruiter.Client.GetJsonAsync("/api/applications/unassigned" + query)).GetProperty("rows").EnumerateArray()];
        var oldest = (await RowsAsync("?sort=Received&dir=Asc")).Select(r => r.GetProperty("receivedAt").GetDateTimeOffset()).ToList();
        Assert.Equal(oldest.Order(), oldest);
        var newest = (await RowsAsync("?dir=Desc")).Select(r => r.GetProperty("receivedAt").GetDateTimeOffset()).ToList();
        Assert.Equal(newest.OrderDescending(), newest);
        foreach (var dir in new[] { "Asc", "Desc" })
        {
            var names = (await RowsAsync($"?sort=Candidate&dir={dir}&offset=0")).Select(r => r.GetProperty("candidateName").GetString()).ToList();
            var named = names.TakeWhile(n => n is not null).Select(n => char.ToLowerInvariant(n![0])).ToList();
            Assert.All(names.SkipWhile(n => n is not null), Assert.Null); // empty names last
            Assert.Equal(dir == "Asc" ? named.Order() : named.OrderDescending(), named);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await recruiter.Client.GetAsync("/api/applications/unassigned?sort=Salary")).StatusCode);

        var job = await LegacyJobAsync(admin.Client, "Data Analyst (legacy)");
        var ids = (await recruiter.Client.GetJsonAsync("/api/applications/unassigned?filter=Backlog")).GetProperty("rows").EnumerateArray()
            .Take(5).Select(r => r.GetProperty("applicationId").GetGuid()).ToList();
        var result = await recruiter.Client.PostJsonAsync("/api/applications/bulk-assign", new { applicationIds = ids.Append(Guid.NewGuid()), jobId = job });
        Assert.Equal((5, 1), (result.GetProperty("assigned").GetInt32(), result.GetProperty("skipped").GetInt32()));
        Assert.Equal(25, (await recruiter.Client.GetJsonAsync("/api/applications/unassigned?filter=Backlog")).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await recruiter.Client.PostAsync("/api/applications/bulk-assign", new { applicationIds = Array.Empty<Guid>(), jobId = job })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await recruiter.Client.PostAsync("/api/applications/bulk-assign",
            new { applicationIds = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()), jobId = job })).StatusCode);
    }

    // ---- fakes -------------------------------------------------------------------------------------------------

    /// <summary>Answers attribution like a careful model would: an accounting subject maps to the accounting job with 0.92,
    /// anything else gets a 0.4 guess at the second listed job (a suggestion only).</summary>
    private sealed class FakeLlm : ILlmProvider
    {
        public ConcurrentQueue<LlmJsonRequest> Requests { get; } = new();
        public string Id => "fake";
        public LlmDataPolicy DataPolicy => LlmDataPolicy.NoTraining;

        public Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            var value = (T)(object)JsonDocument.Parse(Answer(request)).RootElement.Clone();
            return Task.FromResult(new LlmResult<T>(value, "fake-model", request.Input.Length / 4, 20));
        }

        public static string Answer(LlmJsonRequest request)
        {
            var input = request.Input;
            var jobsJson = input[(input.IndexOf("<jobs>", StringComparison.Ordinal) + 6)..input.IndexOf("</jobs>", StringComparison.Ordinal)];
            var jobs = JsonNode.Parse(jobsJson)!.AsArray();
            var subject = input.Split('\n').First(l => l.StartsWith("subject:", StringComparison.Ordinal));
            string json;
            if (subject.Contains("ccount", StringComparison.OrdinalIgnoreCase))
            {
                var id = jobs.First(j => j!["title"]!.GetValue<string>().StartsWith("Accountant", StringComparison.Ordinal))!["id"]!.GetValue<string>();
                json = $$"""{"job_id":"{{id}}","confidence":0.92,"reason":"Subject names the accounting role."}""";
            }
            else
            {
                var id = jobs.First(j => !j!["title"]!.GetValue<string>().StartsWith("Accountant", StringComparison.Ordinal))!["id"]!.GetValue<string>();
                json = $$"""{"job_id":"{{id}}","confidence":0.4,"reason":"Weak match on dates only."}""";
            }
            return json;
        }

        public Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct) => throw new NotSupportedException();
        public Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A provider batch: answers everything like <see cref="FakeLlm"/>, except one item it loses.</summary>
    private sealed class FakeBatchLlm : ILlmProvider, ILlmProviderFactory
    {
        public List<BatchRequest> Submitted { get; } = [];
        public bool Finished { get; set; }
        public string Id => "batch";
        public LlmDataPolicy DataPolicy => LlmDataPolicy.NoTraining;
        public ILlmProvider Create(LlmProviderConfig config) => this;

        public Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct) => throw new InvalidOperationException("Batch only.");

        public Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct)
        {
            Submitted.AddRange(requests);
            return Task.FromResult(new BatchHandle(Id, "batches/fake1"));
        }

        public Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct) => Task.FromResult(!Finished
            ? new BatchStatus(BatchState.Running, [])
            : new BatchStatus(BatchState.Succeeded, [.. Submitted.Skip(1).Select(r => new BatchItemResult(r.Key,
                new LlmResult<JsonElement>(JsonDocument.Parse(FakeLlm.Answer(r.Request)).RootElement.Clone(), "fake-batch-model", 1_000_000, 0,
                    "gemini-batch", null, CostUsd: 0.15m), null))]));
    }

    private sealed class Router(ILlmProvider provider) : ILlmProviderRouter
    {
        public Task<ILlmProvider?> ProviderForAsync(string purpose, CancellationToken ct) => Task.FromResult<ILlmProvider?>(provider);
    }

}
