using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using Xunit;

namespace TalentReservoir.IntegrationTests;

/// <summary>"Write with AI" on the job form (ADR 0024): queued by the API, answered by the Worker, read by the person who asked.</summary>
[Collection(PostgresGroup.Name)]
public sealed class JobTextDraftTests : IDisposable
{
    private static readonly string[] SampleResponsibilities = ["- Close the month<br>", "Close the month"];
    private static readonly string[] SampleNiceToHave = ["SAP", "IFRS"];

    private readonly FakeLlm _llm = new();
    private readonly TestApi _api;
    private readonly List<Guid> _orgs = [];

    public JobTextDraftTests(PostgresFixture pg) => _api = new TestApi(pg, services: s =>
    {
        s.AddLlm();
        s.RemoveAll<ILlmProviderRouter>();
        s.AddSingleton<ILlmProviderRouter>(new Router(_llm));
        s.AddScoped<IPipelineStage, TalentReservoir.Infrastructure.Jobs.JobTextDraftStage>(); // a Worker stage; the API host lacks it
    });

    public void Dispose()
    {
        // Stages run directly here: remove what was queued, so other classes' drains do not meet it.
        foreach (var org in _orgs)
            DbAsync(org, db => db.PipelineJobs.Where(j => j.Kind == PipelineKinds.JobTextDraft).ExecuteDeleteAsync()).GetAwaiter().GetResult();
        _api.Dispose();
    }

    private async Task<Guid> NewOrgAsync()
    {
        var org = await _api.CreateOrgAsync();
        _orgs.Add(org);
        return org;
    }

    private Task<T> DbAsync<T>(Guid org, Func<AppDbContext, Task<T>> action) => _api.InScopeAsync(async sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return await action(sp.GetRequiredService<AppDbContext>());
    });

    private Task<StageOutcome> RunAsync(Guid org, Guid id) => _api.InScopeAsync(async sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return await sp.GetServices<IPipelineStage>().Single(s => s.Kind == PipelineKinds.JobTextDraft).RunAsync(id, PipelinePriority.Live, default);
    });

    private static async Task<JsonElement> AskAsync(TestClient client, object body)
    {
        var resp = await client.PostAsync("/api/jobs/text-drafts", body);
        await TestClient.EnsureAsync(resp, HttpStatusCode.Accepted);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static object Ask(string language = "ar", string title = "Senior Accountant") => new
    {
        title, department = "Finance, ask hr.lead@example.com", location = "Erbil", employmentType = "FullTime", seniority = "Senior", language,
    };

    [Fact]
    public async Task The_AI_drafts_a_description_and_requirements_in_the_chosen_language_from_redacted_fields()
    {
        var org = await NewOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        _llm.Routed = LlmPurpose.PostWriting; // no route of its own: the post writing route serves it
        var asked = await AskAsync(recruiter.Client, Ask());
        Assert.Equal("Pending", asked.GetProperty("status").GetString());
        var id = asked.GetProperty("id").GetGuid();
        Assert.True(await DbAsync(org, db => db.PipelineJobs.AnyAsync(j => j.Kind == PipelineKinds.JobTextDraft && j.EntityId == id)));

        await RunAsync(org, id);
        var draft = await recruiter.Client.GetJsonAsync($"/api/jobs/text-drafts/{id}");
        Assert.Equal("Ready", draft.GetProperty("status").GetString());
        // The app lays out the parts: bullets, HTML breaks and repeats from the model are cleaned up.
        Assert.Equal("Keeps the books.\n\n## Responsibilities\n- Close the month", draft.GetProperty("descriptionMd").GetString());
        Assert.Equal("- IFRS\n- SAP (nice to have)", draft.GetProperty("requirementsMd").GetString());
        Assert.Equal("fake-model", draft.GetProperty("model").GetString());
        Assert.Equal("job_writing.v2", draft.GetProperty("promptVersion").GetString());

        var request = _llm.Requests.Single();
        Assert.Equal(LlmPurpose.JobWriting, request.Purpose);
        Assert.Equal("job_text.v2", request.SchemaName);
        Assert.Contains("Arabic", request.SystemPrompt, StringComparison.Ordinal);
        Assert.EndsWith("Write every field in Arabic.", request.Input, StringComparison.Ordinal);
        Assert.Contains("age", request.SystemPrompt, StringComparison.Ordinal); // rule 4 is in the instructions
        Assert.Contains("Senior Accountant", request.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("hr.lead@example.com", request.Input + request.SystemPrompt, StringComparison.Ordinal);
        Assert.Equal([LlmPurpose.JobWriting, LlmPurpose.PostWriting], _llm.Asked);

        await RunAsync(org, id); // again: nothing changes (rule 10)
        Assert.Single(_llm.Requests);
    }

    [Fact]
    public async Task Lines_naming_a_protected_attribute_are_left_out_of_the_draft_and_counted()
    {
        var org = await NewOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        _llm.Routed = LlmPurpose.JobWriting;
        _llm.Requirements = ["IFRS reporting", "Male candidates only", "يجب أن يكون العمر أقل من 30 سنة", "3 years in audit"];
        var id = (await AskAsync(recruiter.Client, Ask("en"))).GetProperty("id").GetGuid();
        await RunAsync(org, id);
        var draft = await recruiter.Client.GetJsonAsync($"/api/jobs/text-drafts/{id}");
        Assert.Equal("- IFRS reporting\n- 3 years in audit\n- SAP (nice to have)\n- IFRS (nice to have)", draft.GetProperty("requirementsMd").GetString());
        Assert.Equal(2, draft.GetProperty("removedLines").GetInt32());
    }

    [Fact]
    public async Task A_draft_nobody_waits_for_any_more_fails_without_calling_the_AI()
    {
        var org = await NewOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        _llm.Routed = LlmPurpose.JobWriting;
        var id = (await AskAsync(recruiter.Client, Ask("en"))).GetProperty("id").GetGuid();
        await DbAsync(org, db => db.JobTextDrafts.Where(d => d.Id == id).ExecuteUpdateAsync(u => u.SetProperty(d => d.CreatedAt, d => d.CreatedAt.AddMinutes(-5))));
        await RunAsync(org, id);
        Assert.Equal("Failed", (await recruiter.Client.GetJsonAsync($"/api/jobs/text-drafts/{id}")).GetProperty("status").GetString());
        Assert.Empty(_llm.Requests);

        // A newer request supersedes an old pending one; a second while the first is still fresh waits (409).
        await DbAsync(org, db => db.JobTextDrafts.Where(d => d.Id == id).ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, JobTextDraftStatus.Pending)));
        var next = (await AskAsync(recruiter.Client, Ask("en"))).GetProperty("id").GetGuid();
        Assert.Equal("Failed", (await recruiter.Client.GetJsonAsync($"/api/jobs/text-drafts/{id}")).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await recruiter.Client.PostAsync("/api/jobs/text-drafts", Ask())).StatusCode);
        Assert.Equal("Pending", (await recruiter.Client.GetJsonAsync($"/api/jobs/text-drafts/{next}")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Without_a_provider_the_draft_fails_at_once_with_a_reason()
    {
        var org = await NewOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var id = (await AskAsync(admin.Client, Ask("en"))).GetProperty("id").GetGuid();
        Assert.True((await RunAsync(org, id)).Completed);
        var draft = await admin.Client.GetJsonAsync($"/api/jobs/text-drafts/{id}");
        Assert.Equal("Failed", draft.GetProperty("status").GetString());
        Assert.Contains("No AI provider", draft.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_staff_ask_only_the_asker_reads_and_each_person_has_an_hourly_limit()
    {
        var org = await NewOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var other = await _api.CreateUserAsync(org, Roles.Admin);
        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PostAsync("/api/jobs/text-drafts", Ask())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await recruiter.Client.PostAsync("/api/jobs/text-drafts", Ask("fr"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await recruiter.Client.PostAsync("/api/jobs/text-drafts", Ask(title: " "))).StatusCode);

        var id = (await AskAsync(recruiter.Client, Ask())).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/jobs/text-drafts/{id}")).StatusCode);
        var otherOrg = await _api.CreateUserAsync(await NewOrgAsync(), Roles.Admin);
        Assert.Equal(HttpStatusCode.NotFound, (await otherOrg.Client.GetAsync($"/api/jobs/text-drafts/{id}")).StatusCode);

        for (var i = 1; i < JobTextDraft.HourlyLimit; i++)
        {
            await Finish(org);
            await TestClient.EnsureAsync(await recruiter.Client.PostAsync("/api/jobs/text-drafts", Ask()), HttpStatusCode.Accepted);
        }
        await Finish(org);
        var over = await recruiter.Client.PostAsync("/api/jobs/text-drafts", Ask());
        Assert.Equal((HttpStatusCode)429, over.StatusCode);
        await TestClient.EnsureAsync(await other.Client.PostAsync("/api/jobs/text-drafts", Ask()), HttpStatusCode.Accepted); // per person
    }

    /// <summary>Marks every pending draft of the org answered, as the Worker would.</summary>
    private Task<int> Finish(Guid org) =>
        DbAsync(org, db => db.JobTextDrafts.Where(d => d.Status == JobTextDraftStatus.Pending).ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, JobTextDraftStatus.Ready)));

    private sealed class FakeLlm : ILlmProvider
    {
        public string? Routed { get; set; }
        public string[] Requirements { get; set; } = ["IFRS"];
        public ConcurrentQueue<LlmJsonRequest> Requests { get; } = new();
        public ConcurrentQueue<string> Asked { get; } = new();
        public string Id => "fake";
        public LlmDataPolicy DataPolicy => LlmDataPolicy.NoTraining;

        public Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            var value = (T)(object)JsonSerializer.SerializeToElement(new
            {
                summary = "Keeps the books.", responsibilitiesHeading = "Responsibilities", responsibilities = SampleResponsibilities,
                requirements = Requirements, niceToHave = SampleNiceToHave, niceToHaveLabel = "nice to have",
            });
            return Task.FromResult(new LlmResult<T>(value, "fake-model", 100, 50));
        }

        public Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct) => throw new NotSupportedException();
        public Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Serves only the purpose a test routes; records which purposes were asked for.</summary>
    private sealed class Router(FakeLlm llm) : ILlmProviderRouter
    {
        public Task<ILlmProvider?> ProviderForAsync(string purpose, CancellationToken ct)
        {
            llm.Asked.Enqueue(purpose);
            return Task.FromResult<ILlmProvider?>(purpose == llm.Routed ? llm : null);
        }
    }
}
