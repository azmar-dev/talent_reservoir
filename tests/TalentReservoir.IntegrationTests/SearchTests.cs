using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Search;

#pragma warning disable CA1861 // inline arrays are the test data

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 7 acceptance (doc 10, doc 05 §8) against a real Meilisearch: freshness &lt; 5 s, org isolation, HiringManager
/// job scoping, filter and facet correctness, reindex, deep text search and saved searches.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class SearchTests : IClassFixture<MeiliFixture>, IDisposable
{
    private readonly TestApi _api;
    private readonly MeiliFixture _meili;

    public SearchTests(PostgresFixture pg, MeiliFixture meili)
    {
        _meili = meili;
        _api = new TestApi(pg, meili: meili, services: s => s.AddThreatPipeline(PipelineSettings.Default));
    }

    public void Dispose() => _api.Dispose();

    // ---- seeding ----------------------------------------------------------------------------------------

    private sealed record Person
    {
        public required string Name { get; init; }
        public string Title { get; init; } = "Accountant";
        public string[] Skills { get; init; } = [];
        public EducationLevel? Education { get; init; }
        public string? Field { get; init; }
        public decimal? Years { get; init; }
        public string[] Languages { get; init; } = [];
        public string? City { get; init; }
        public Guid[] Jobs { get; init; } = [];
        public string Text { get; init; } = "Experienced professional.";
        public CandidateStatus Status { get; init; } = CandidateStatus.Active;
        public string[] Tags { get; init; } = [];
        public short? Fit { get; init; }
        public DateTimeOffset? LastSeen { get; init; }
        public string? Email { get; init; }
        public string? Phone { get; init; }
    }

    private int _seq;

    private Task<T> InOrgAsync<T>(Guid org, Func<AppDbContext, IServiceProvider, Task<T>> action) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return action(sp.GetRequiredService<AppDbContext>(), sp);
    });

    private Task<Guid> JobAsync(Guid org, string title) => InOrgAsync(org, async (db, _) =>
    {
        var seq = Interlocked.Increment(ref _seq);
        var job = new Job { Id = Guid.CreateVersion7(), Code = $"JOB-2026-{seq:D4}-S", CodePrefix = "JOB", CodeYear = 2026, CodeSeq = seq, Title = title };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    });

    /// <summary>Candidate, primary document (with text), profile rows, applications, and its outbox entry.</summary>
    private Task<(Guid Id, string Code)> SeedAsync(Guid org, Person p) => InOrgAsync(org, async (db, _) =>
    {
        var now = DateTimeOffset.UtcNow;
        var source = await db.MailSources.FirstOrDefaultAsync();
        if (source is null)
        {
            source = new MailSource { Id = Guid.CreateVersion7(), Name = "cv", Kind = MailSourceKind.Graph, Address = "cv@example.test", Mode = MailSourceMode.Live };
            db.MailSources.Add(source);
        }
        var sha = RandomNumberGenerator.GetBytes(32);
        db.StoredFiles.Add(new StoredFile { Sha256 = sha, SizeBytes = 10, Tier = StorageTier.Clean, AvStatus = AvStatus.Clean, CreatedAt = now });
        var document = new CvDocument
        {
            Id = Guid.CreateVersion7(), FileSha256 = sha, SanitizedPdfSha256 = sha, TextSha256 = RandomNumberGenerator.GetBytes(32),
            TextNormalizedSha256 = RandomNumberGenerator.GetBytes(32), Kind = "pdf", PageCount = 1, PagesProcessed = 1, TextContent = p.Text, CreatedAt = now, DocType = DocumentType.Cv,
        };
        db.CvDocuments.Add(document);
        await db.SaveChangesAsync();

        var seq = Interlocked.Increment(ref _seq) + 1000;
        var candidate = new Candidate
        {
            Id = Guid.CreateVersion7(), Code = Candidate.FormatCode(seq), CodeSeq = seq, FullName = p.Name, Headline = $"{p.Title} · {p.Years} yrs",
            LocationCity = p.City, PrimaryEmail = p.Email, PrimaryPhoneE164 = p.Phone, YearsExperience = p.Years, HighestEducationLevel = p.Education, PrimaryDocumentId = document.Id,
            FirstSeenAt = now.AddDays(-30), LastSeenAt = p.LastSeen ?? now, TimesReceived = Math.Max(1, p.Jobs.Length), Status = p.Status, Tags = p.Tags,
            JobIds = p.Jobs, CreatedAt = now, UpdatedAt = now, GeneralQualityScore = 60,
        };
        db.Candidates.Add(candidate);
        await db.SaveChangesAsync();
        document.CandidateId = candidate.Id;

        foreach (var name in p.Skills)
        {
            var skill = await db.Skills.SingleOrDefaultAsync(s => s.Name == name);
            if (skill is null)
            {
                skill = new Skill { Id = Guid.CreateVersion7(), Name = name, CreatedAt = now };
                db.Skills.Add(skill);
            }
            db.CandidateSkills.Add(new CandidateSkill { CandidateId = candidate.Id, SkillId = skill.Id });
        }
        db.CandidateExperience.Add(new CandidateExperience
        {
            Id = Guid.CreateVersion7(), CandidateId = candidate.Id, Ordinal = 0, Title = p.Title, TitleNormalized = p.Title.ToLowerInvariant(), Company = "Example Co", IsCurrent = true,
        });
        if (p.Education is { } level)
            db.CandidateEducation.Add(new CandidateEducation { Id = Guid.CreateVersion7(), CandidateId = candidate.Id, Level = level.ToString(), Field = p.Field });
        foreach (var language in p.Languages)
            db.CandidateLanguages.Add(new CandidateLanguage { CandidateId = candidate.Id, Language = language, Proficiency = "fluent" });
        foreach (var job in p.Jobs)
        {
            var message = new MailMessage
            {
                Id = Guid.CreateVersion7(), SourceId = source.Id, ProviderMessageId = "m-" + Guid.NewGuid().ToString("N"), ReceivedAt = now, Subject = "CV",
                AttachmentCount = 1, CreatedAt = now, JobId = job, JobMatch = JobMatch.Exact,
            };
            db.MailMessages.Add(message);
            db.Applications.Add(new JobApplication
            {
                Id = Guid.CreateVersion7(), CandidateId = candidate.Id, JobId = job, DocumentId = document.Id, MessageId = message.Id, SourceId = source.Id,
                ReceivedAt = now, FitScore = p.Fit, CreatedAt = now, UpdatedAt = now,
            });
        }
        db.SearchOutbox.Add(new SearchOutboxEntry { EntityId = candidate.Id, Op = SearchOp.Upsert, CreatedAt = now });
        await db.SaveChangesAsync();
        return (candidate.Id, candidate.Code);
    });

    private async Task IndexAllAsync()
    {
        var indexer = _api.Factory.Services.GetRequiredService<SearchIndexer>();
        for (var i = 0; i < 100; i++)
            if (await indexer.RunOnceAsync(default) == 0) return;
        throw new InvalidOperationException("The outbox did not drain.");
    }

    private static async Task<JsonElement> SearchAsync(TestClient client, object body)
    {
        var resp = await client.PostAsync("/api/search/candidates", body);
        await TestClient.EnsureAsync(resp, HttpStatusCode.OK);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static List<string> Codes(JsonElement result) =>
        [.. result.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("code").GetString()!).Order()];

    // ---- acceptance: freshness ---------------------------------------------------------------------------

    [Fact]
    public async Task A_processed_candidate_is_searchable_within_five_seconds()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await IndexAllAsync(); // start from an empty outbox, as in steady state

        using var cts = new CancellationTokenSource();
        var loop = _api.Factory.Services.GetRequiredService<SearchIndexer>().RunLoopAsync(cts.Token);
        try
        {
            var clock = Stopwatch.StartNew();
            var (_, code) = await SeedAsync(org, new Person { Name = "Freshness Probe", Skills = ["Quickfire"] });
            while (true)
            {
                if (Codes(await SearchAsync(admin.Client, new { q = code })).Contains(code)) break;
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "Not searchable within 5 s.");
                await Task.Delay(100);
            }
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Took {clock.Elapsed.TotalMilliseconds:0} ms.");
        }
        finally
        {
            await cts.CancelAsync();
            await loop;
        }
    }

    // ---- acceptance: org isolation -----------------------------------------------------------------------

    [Fact]
    public async Task A_candidate_from_another_org_is_never_returned()
    {
        var orgA = await _api.CreateOrgAsync();
        var orgB = await _api.CreateOrgAsync();
        var a = await _api.CreateUserAsync(orgA, Roles.Admin);
        var (_, codeA) = await SeedAsync(orgA, new Person { Name = "Ada Isolated", Skills = ["Zyxquant"], Text = "Built the zyxquant ledger tool." });
        var (_, codeB) = await SeedAsync(orgB, new Person { Name = "Bea Isolated", Skills = ["Zyxquant"], Text = "Built the zyxquant ledger tool." });
        await IndexAllAsync();

        Assert.Equal([codeA], Codes(await SearchAsync(a.Client, new { q = "zyxquant" })));
        Assert.DoesNotContain(codeB, Codes(await SearchAsync(a.Client, new { q = codeB, filters = new { status = new[] { "Active" } } })));
        var facets = await SearchAsync(a.Client, new { q = "", filters = new { skills = new[] { "Zyxquant" } }, facets = new[] { "skills" } });
        Assert.Equal(1, facets.GetProperty("facets").GetProperty("skills").GetProperty("Zyxquant").GetInt32());

        // A filter value cannot break out of its quotes to widen the org filter.
        var injected = await SearchAsync(a.Client, new { q = "", filters = new { skills = new[] { "x\" OR org_id = \"" + orgB } } });
        Assert.Equal(0, injected.GetProperty("total").GetInt32());

        var text = await a.Client.PostJsonAsync("/api/search/text", new { text = "zyxquant ledger" });
        Assert.Equal([codeA], text.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("code").GetString()!).ToList());
    }

    // ---- HiringManager scoping ---------------------------------------------------------------------------

    [Fact]
    public async Task A_hiring_manager_finds_only_applicants_to_their_jobs_and_sees_only_those_jobs()
    {
        var org = await _api.CreateOrgAsync();
        var j1 = await JobAsync(org, "Payroll Lead");
        var j2 = await JobAsync(org, "Treasury Analyst");
        var (_, c1) = await SeedAsync(org, new Person { Name = "One Scope", Skills = ["Scopeskill"], Jobs = [j1], Text = "scopeword phrase here", Fit = 40 });
        var (_, c2) = await SeedAsync(org, new Person { Name = "Two Scope", Skills = ["Scopeskill"], Jobs = [j2], Text = "scopeword phrase here", Fit = 95 });
        var (_, c3) = await SeedAsync(org, new Person { Name = "Three Scope", Skills = ["Scopeskill"], Jobs = [j1, j2], Text = "scopeword phrase here", Fit = 92 });
        var (_, c4) = await SeedAsync(org, new Person { Name = "Four Scope", Skills = ["Scopeskill"], Text = "scopeword phrase here" });
        await IndexAllAsync();

        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        var idle = await _api.CreateUserAsync(org, Roles.HiringManager);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        await InOrgAsync(org, async (db, _) =>
        {
            db.UserJobAccess.Add(new UserJobAccess { UserId = manager.Id, JobId = j1, GrantedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });

        var seen = await SearchAsync(manager.Client, new { q = "scopeskill", pageSize = 50 });
        Assert.Equal(new[] { c1, c3 }.Order(), Codes(seen));
        foreach (var hit in seen.GetProperty("hits").EnumerateArray())
        {
            Assert.Equal([j1], hit.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("id").GetGuid()).ToList());
            Assert.Equal("Payroll Lead", hit.GetProperty("jobs")[0].GetProperty("label").GetString()![.."Payroll Lead".Length]);
            Assert.Equal(JsonValueKind.Null, hit.GetProperty("bestFitScore").ValueKind); // spans other jobs' scores (review M1)
        }
        // Another job's id reveals nothing: asked-for jobs are intersected with the manager's (review L1).
        Assert.Empty(Codes(await SearchAsync(manager.Client, new { q = "scopeskill", filters = new { jobIds = new[] { j2 } } })));
        Assert.Equal(new[] { c1, c3 }.Order(), Codes(await SearchAsync(manager.Client, new { q = "scopeskill", filters = new { jobIds = new[] { j1, j2 } } })));
        // A fit-score floor or sort cannot probe other jobs' scores either: both are ignored.
        Assert.Equal(new[] { c1, c3 }.Order(), Codes(await SearchAsync(manager.Client, new { q = "scopeskill", filters = new { minFitScore = 90 } })));
        Assert.Equal(2, (await SearchAsync(manager.Client, new { q = "scopeskill", sort = "best_fit_score:desc" })).GetProperty("total").GetInt32());
        var recruiterHits = (await SearchAsync(recruiter.Client, new { q = "scopeskill", filters = new { minFitScore = 90 } }));
        Assert.Equal(new[] { c2, c3 }.Order(), Codes(recruiterHits));

        Assert.Empty(Codes(await SearchAsync(idle.Client, new { q = "scopeskill" })));
        Assert.Equal(new[] { c1, c2, c3, c4 }.Order(), Codes(await SearchAsync(recruiter.Client, new { q = "scopeskill", pageSize = 50 })));

        var text = await manager.Client.PostJsonAsync("/api/search/text", new { text = "scopeword phrase" });
        Assert.Equal(new[] { c1, c3 }.Order(), text.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("code").GetString()!).Order());
    }

    // ---- acceptance: filters and facets ------------------------------------------------------------------

    [Fact]
    public async Task Filters_and_facet_counts_match_the_data()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var job = await JobAsync(org, "Facet Role");
        var people = new[]
        {
            new Person { Name = "F One", Skills = ["Facetalpha", "Facetbeta"], Education = EducationLevel.Bachelor, Field = "Accounting", Years = 2, Languages = ["English"], City = "Northtown", Jobs = [job], Fit = 80, Tags = ["shortlist"] },
            new Person { Name = "F Two", Skills = ["Facetalpha"], Education = EducationLevel.Master, Field = "Finance", Years = 6, Languages = ["English", "Arabic"], City = "Northtown", Jobs = [job], Fit = 55 },
            new Person { Name = "F Three", Skills = ["Facetbeta"], Education = EducationLevel.HighSchool, Years = 12, Languages = ["Kurdish"], City = "Southtown" },
            new Person { Name = "F Four", Skills = ["Facetalpha", "Facetbeta", "Facetgamma"], Education = EducationLevel.PhD, Field = "Accounting", Years = 9, Languages = ["English"], City = "Southtown", Status = CandidateStatus.Hired },
            new Person { Name = "F Five", Skills = ["Facetgamma"], Years = 0.5m, City = "Northtown", Status = CandidateStatus.DoNotContact, LastSeen = new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero) },
        };
        var codes = new List<string>();
        foreach (var person in people) codes.Add((await SeedAsync(org, person)).Code);
        await IndexAllAsync();

        string[] facetNames = ["skills", "education_level", "languages", "location_city", "status", "tags"];
        var all = await SearchAsync(admin.Client, new { q = "", facets = facetNames, pageSize = 50 });
        Assert.Equal(5, all.GetProperty("total").GetInt32());
        var f = all.GetProperty("facets");
        Assert.Equal(new Dictionary<string, int> { ["Facetalpha"] = 3, ["Facetbeta"] = 3, ["Facetgamma"] = 2 }, Counts(f, "skills"));
        Assert.Equal(new Dictionary<string, int> { ["Northtown"] = 3, ["Southtown"] = 2 }, Counts(f, "location_city"));
        Assert.Equal(new Dictionary<string, int> { ["English"] = 3, ["Arabic"] = 1, ["Kurdish"] = 1 }, Counts(f, "languages"));
        Assert.Equal(new Dictionary<string, int> { ["Active"] = 3, ["Hired"] = 1, ["DoNotContact"] = 1 }, Counts(f, "status"));
        Assert.Equal(new Dictionary<string, int> { ["shortlist"] = 1 }, Counts(f, "tags"));

        // Facets follow the filters.
        var filtered = await SearchAsync(admin.Client, new { q = "", filters = new { cities = new[] { "Northtown" } }, facets = facetNames });
        Assert.Equal(new Dictionary<string, int> { ["Facetalpha"] = 2, ["Facetbeta"] = 1, ["Facetgamma"] = 1 }, Counts(filtered.GetProperty("facets"), "skills"));

        Assert.Equal(Pick(codes, 0, 3), Codes(await SearchAsync(admin.Client, new { filters = new { skills = new[] { "Facetalpha", "Facetbeta" } } })));
        Assert.Equal(Pick(codes, 0, 1, 2, 3), Codes(await SearchAsync(admin.Client, new { filters = new { skills = new[] { "Facetalpha", "Facetbeta" }, skillsMode = "any" } })));
        Assert.Equal(Pick(codes, 1, 3), Codes(await SearchAsync(admin.Client, new { filters = new { educationMinRank = (int)EducationLevel.Master } })));
        Assert.Equal(Pick(codes, 1, 3), Codes(await SearchAsync(admin.Client, new { filters = new { yearsMin = 3, yearsMax = 10 } })));
        Assert.Equal(Pick(codes, 0, 3), Codes(await SearchAsync(admin.Client, new { filters = new { degreeFields = new[] { "Accounting" } } })));
        Assert.Equal(Pick(codes, 0, 1, 3), Codes(await SearchAsync(admin.Client, new { filters = new { languages = new[] { "English" } } })));
        Assert.Equal(Pick(codes, 1), Codes(await SearchAsync(admin.Client, new { filters = new { languages = new[] { "English", "Arabic" } } })));
        Assert.Equal(Pick(codes, 0, 1), Codes(await SearchAsync(admin.Client, new { filters = new { jobIds = new[] { job } } })));
        Assert.Equal(Pick(codes, 0), Codes(await SearchAsync(admin.Client, new { filters = new { minFitScore = 70 } })));
        Assert.Equal(Pick(codes, 3, 4), Codes(await SearchAsync(admin.Client, new { filters = new { status = new[] { "Hired", "DoNotContact" } } })));
        Assert.Equal(Pick(codes, 4), Codes(await SearchAsync(admin.Client, new { filters = new { receivedFrom = "2025-01-01", receivedTo = "2025-12-31" } })));
        Assert.Equal(Pick(codes, 0), Codes(await SearchAsync(admin.Client, new { filters = new { tags = new[] { "shortlist" } } })));

        var sorted = await SearchAsync(admin.Client, new { sort = "years_experience:desc", pageSize = 2 });
        Assert.Equal([codes[2], codes[3]], sorted.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("code").GetString()!).ToList());
        Assert.Equal(3, sorted.GetProperty("totalPages").GetInt32());
        // Either direction: fewest years first (0.5, then 2).
        var ascending = await SearchAsync(admin.Client, new { sort = "years_experience:asc", pageSize = 2 });
        Assert.Equal([codes[4], codes[0]], ascending.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("code").GetString()!).ToList());
    }

    private static Dictionary<string, int> Counts(JsonElement facets, string name) =>
        facets.GetProperty(name).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());

    private static List<string> Pick(List<string> codes, params int[] indexes) => [.. indexes.Select(i => codes[i]).Order()];

    // ---- relevance details ---------------------------------------------------------------------------------

    [Fact]
    public async Task Highlights_are_plain_segments_and_synonyms_and_typos_match()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var (_, code) = await SeedAsync(org, new Person { Name = "Hilda Markup <b>x</b>", Title = "Treasurer", Skills = ["JavaScript"] });
        await IndexAllAsync();

        var hit = (await SearchAsync(admin.Client, new { q = "Treasurer Hilda" })).GetProperty("hits").EnumerateArray().Single(h => h.GetProperty("code").GetString() == code);
        var title = hit.GetProperty("highlights").GetProperty("current_title").EnumerateArray().ToList();
        Assert.Contains(title, s => s.GetProperty("match").GetBoolean() && s.GetProperty("text").GetString() == "Treasurer");
        var name = string.Concat(hit.GetProperty("highlights").GetProperty("full_name").EnumerateArray().Select(s => s.GetProperty("text").GetString()));
        Assert.Equal("Hilda Markup <b>x</b>", name); // text, never HTML to render

        Assert.Contains(code, Codes(await SearchAsync(admin.Client, new { q = "js" })));       // curated synonym
        Assert.Contains(code, Codes(await SearchAsync(admin.Client, new { q = "Treasurrer" }))); // one typo
        var wrongCode = code[..^1] + (code[^1] == '9' ? '8' : (char)(code[^1] + 1));
        Assert.Equal([code], Codes(await SearchAsync(admin.Client, new { q = code.ToLowerInvariant() }))); // a code is an exact lookup
        Assert.Empty(Codes(await SearchAsync(admin.Client, new { q = wrongCode })));
    }

    [Fact]
    public async Task Merged_candidates_leave_the_index_and_the_summary_has_no_contacts()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var (keep, keepCode) = await SeedAsync(org, new Person { Name = "Keep Mergetest", Skills = ["Mergeskill"] });
        var (gone, goneCode) = await SeedAsync(org, new Person
        {
            Name = "Gone Mergetest", Skills = ["Mergeskill"], Text = "Gone Mergetest\nmerge.probe@example.test +1 202 555 0147\nSenior payroll accountant.",
        });
        await IndexAllAsync();
        Assert.Equal(new[] { keepCode, goneCode }.Order(), Codes(await SearchAsync(admin.Client, new { q = "mergeskill" })));
        Assert.DoesNotContain(goneCode, Codes(await SearchAsync(admin.Client, new { q = "merge.probe@example.test" })));

        var summary = await _api.Factory.Services.GetRequiredService<MeiliClient>().SearchAsync(SearchSchema.Index,
            new JsonObject { ["q"] = "", ["filter"] = $"org_id = \"{org}\"", ["attributesToRetrieve"] = new JsonArray("id", "summary_text") }, default);
        var text = summary.GetProperty("hits").EnumerateArray().Single(h => h.GetProperty("id").GetString() == gone.ToString()).GetProperty("summary_text").GetString()!;
        Assert.DoesNotContain("example.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain("555", text, StringComparison.Ordinal);
        Assert.Contains("payroll", text, StringComparison.Ordinal);

        await InOrgAsync(org, async (db, _) =>
        {
            var c = await db.Candidates.SingleAsync(x => x.Id == gone);
            c.MergedIntoId = keep;
            db.SearchOutbox.Add(new SearchOutboxEntry { EntityId = gone, Op = SearchOp.Delete, CreatedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });
        await IndexAllAsync();
        Assert.Equal([keepCode], Codes(await SearchAsync(admin.Client, new { q = "mergeskill" })));
    }

    // ---- reindex --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Reindex_rebuilds_from_postgres_per_org_and_in_full()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var (id, code) = await SeedAsync(org, new Person { Name = "Re Index", Skills = ["Reindexskill"] });
        await IndexAllAsync();
        var meili = _api.Factory.Services.GetRequiredService<MeiliClient>();

        // Lost from the index (and a stray document Postgres does not know): the org rebuild fixes both.
        await meili.WaitAsync(await meili.DeleteDocumentsAsync(SearchSchema.Index, [id], default), default);
        var stray = Guid.NewGuid();
        await meili.WaitAsync(await meili.AddOrReplaceAsync(SearchSchema.Index, [new JsonObject
        {
            ["id"] = stray.ToString(), ["org_id"] = org.ToString(), ["code"] = "C-STRAY", ["full_name"] = "Stray Reindexskill", ["skills"] = new JsonArray("Reindexskill"),
            ["indexed_at"] = 0, ["status"] = "Active",
        }], default), default);
        Assert.Equal(["C-STRAY"], Codes(await SearchAsync(admin.Client, new { q = "reindexskill" })));

        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/search/reindex"), HttpStatusCode.Accepted);
        var status = await admin.Client.GetJsonAsync("/api/admin/search");
        Assert.True(status.GetProperty("rebuildQueued").GetBoolean());
        var runner = _api.Factory.Services.GetRequiredService<PipelineRunner>();
        while (await runner.RunNextAsync(PipelineKinds.SearchReindex, "test", default)) { }
        Assert.Equal([code], Codes(await SearchAsync(admin.Client, new { q = "reindexskill" })));
        Assert.Contains(await InOrgAsync(org, (db, _) => db.AuditLog.Select(a => a.Action).ToListAsync()), a => a == AuditActions.SearchReindexRequested);

        // Full rebuild: into candidates_tmp, then swapped; the temporary index is gone afterwards.
        await meili.WaitAsync(await meili.DeleteDocumentsAsync(SearchSchema.Index, [id], default), default);
        var count = await _api.Factory.Services.GetRequiredService<SearchReindexer>().RebuildAllAsync(default);
        Assert.True(count >= 1);
        Assert.Equal([code], Codes(await SearchAsync(admin.Client, new { q = "reindexskill" })));
        Assert.False(await meili.IndexExistsAsync(SearchSchema.TempIndex, default));
        status = await admin.Client.GetJsonAsync("/api/admin/search");
        Assert.True(status.GetProperty("available").GetBoolean());
        Assert.Equal(1, status.GetProperty("indexedCandidates").GetInt32());
    }

    [Fact]
    public async Task Recruiters_cannot_rebuild_or_see_the_search_status()
    {
        var org = await _api.CreateOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync("/api/admin/search/reindex")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/search")).StatusCode);
    }

    // ---- deep text ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Deep_text_finds_phrases_and_substrings_with_marked_snippets()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var (_, code) = await SeedAsync(org, new Person
        {
            Name = "Deep Text", Text = "Summary\nLed the commissioning of crude distillation units at a refinery.\nCertified under QX-7741b procedures.",
        });
        await SeedAsync(org, new Person { Name = "Other Text", Text = "Units of crude oil were distilled; commissioning was not part of it." });

        var phrase = await admin.Client.PostJsonAsync("/api/search/text", new { text = "commissioning of crude distillation" });
        var hit = Assert.Single(phrase.GetProperty("hits").EnumerateArray());
        Assert.Equal(code, hit.GetProperty("code").GetString());
        Assert.Contains(hit.GetProperty("snippet").EnumerateArray(), s => s.GetProperty("match").GetBoolean());

        var contains = await admin.Client.PostJsonAsync("/api/search/text", new { text = "qx-7741", mode = "contains" });
        hit = Assert.Single(contains.GetProperty("hits").EnumerateArray());
        Assert.Equal("QX-7741", hit.GetProperty("snippet").EnumerateArray().Single(s => s.GetProperty("match").GetBoolean()).GetProperty("text").GetString());

        // LIKE wildcards are literal.
        Assert.Empty((await admin.Client.PostJsonAsync("/api/search/text", new { text = "QX%7741", mode = "contains" })).GetProperty("hits").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/search/text", new { text = "ab" })).StatusCode);
    }

    // ---- saved searches -------------------------------------------------------------------------------------

    [Fact]
    public async Task Saved_searches_are_private_to_their_owner()
    {
        var org = await _api.CreateOrgAsync();
        var alice = await _api.CreateUserAsync(org, Roles.Recruiter);
        var bob = await _api.CreateUserAsync(org, Roles.Recruiter);
        var query = new { q = "accountant", filters = new { skills = new[] { "IFRS" }, yearsMin = 3 }, sort = "last_seen_at:desc", page = 1, pageSize = 25 };

        var created = await alice.Client.PostAsync("/api/search/saved", new { name = "Senior IFRS", query });
        await TestClient.EnsureAsync(created, HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await alice.Client.PostAsync("/api/search/saved", new { name = "senior ifrs", query })).StatusCode);

        var list = await alice.Client.GetJsonAsync("/api/search/saved");
        var saved = Assert.Single(list.EnumerateArray());
        Assert.Equal("IFRS", saved.GetProperty("query").GetProperty("filters").GetProperty("skills")[0].GetString());
        Assert.Equal(3, saved.GetProperty("query").GetProperty("filters").GetProperty("yearsMin").GetDouble());

        Assert.Empty((await bob.Client.GetJsonAsync("/api/search/saved")).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await bob.Client.DeleteAsync($"/api/search/saved/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.Client.PutAsync($"/api/search/saved/{id}", new { name = "Mine now", query })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await alice.Client.PostAsync("/api/search/saved", new { name = "Bad", query = new { sort = "org_id:asc" } })).StatusCode);
        await TestClient.EnsureAsync(await alice.Client.PutAsync($"/api/search/saved/{id}", new { name = "Renamed", query }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await alice.Client.DeleteAsync($"/api/search/saved/{id}"), HttpStatusCode.NoContent);
    }

    [Theory]
    [InlineData("{\"sort\":\"org_id:asc\"}")]
    [InlineData("{\"facets\":[\"applied_job_ids\"]}")]
    [InlineData("{\"pageSize\":500}")]
    [InlineData("{\"page\":300,\"pageSize\":25}")]
    [InlineData("{\"filters\":{\"status\":[\"Erased\"]}}")]
    [InlineData("{\"filters\":{\"yearsMin\":5,\"yearsMax\":2}}")]
    public async Task Invalid_search_requests_are_rejected(string body)
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/search/candidates", JsonNode.Parse(body))).StatusCode);
    }

    // ---- security review fixes ------------------------------------------------------------------------------

    [Fact]
    public async Task The_api_search_key_is_derived_from_the_master_key_and_can_only_search()
    {
        var meili = _api.Factory.Services.GetRequiredService<MeiliClient>();
        await meili.EnsureSearchKeyAsync(default);
        await meili.EnsureSearchKeyAsync(default); // idempotent

        using var http = new HttpClient { BaseAddress = _meili.Url };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", MeiliFixture.MasterKey);
        var stored = await http.GetFromJsonAsync<JsonElement>($"/keys/{MeiliKeys.SearchKeyUid}");
        var derived = MeiliKeys.Derive(MeiliFixture.MasterKey, MeiliKeys.SearchKeyUid);
        Assert.Equal(stored.GetProperty("key").GetString(), derived); // what gen-secrets.sh computes with openssl

        await _api.Factory.Services.GetRequiredService<SearchIndexSettings>().EnsureAsync(SearchSchema.Index, force: false, default);
        using var api = new HttpClient { BaseAddress = _meili.Url };
        api.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", derived);
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsJsonAsync($"/indexes/{SearchSchema.Index}/search", new { q = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.PostAsJsonAsync($"/indexes/{SearchSchema.Index}/documents", new[] { new { id = "x" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/keys")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.DeleteAsync($"/indexes/{SearchSchema.Index}")).StatusCode);
    }

    [Fact]
    public async Task The_index_lock_is_exclusive_bounded_and_released()
    {
        var db = _api.Factory.Services.GetRequiredService<TalentReservoir.Infrastructure.Configuration.TalentReservoirSettings>().DbApp;
        var first = await SearchIndexLock.TryAcquireAsync(db, default);
        Assert.NotNull(first);
        Assert.Null(await SearchIndexLock.TryAcquireAsync(db, default));
        await Assert.ThrowsAsync<SearchIndexBusyException>(() => SearchIndexLock.AcquireAsync(db, TimeSpan.FromMilliseconds(600), default));
        Assert.Equal(0, await _api.Factory.Services.GetRequiredService<SearchIndexer>().RunOnceAsync(default)); // the indexer gives way
        await first!.DisposeAsync();
        await using var second = await SearchIndexLock.TryAcquireAsync(db, default); // released at once (review L4)
        Assert.NotNull(second);
    }

    [Fact]
    public async Task Renaming_a_job_refreshes_its_applicants_and_contains_needs_four_characters()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var job = await JobAsync(org, "Old Title");
        var (_, code) = await SeedAsync(org, new Person { Name = "Rename Probe", Skills = ["Renameskill"], Jobs = [job] });
        await IndexAllAsync();

        var current = await admin.Client.GetJsonAsync($"/api/jobs/{job}");
        var body = JsonNode.Parse(current.GetRawText())!.AsObject();
        body["title"] = "New Title";
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/jobs/{job}", body), HttpStatusCode.OK);
        await IndexAllAsync();
        var hit = (await SearchAsync(admin.Client, new { q = code })).GetProperty("hits")[0];
        Assert.StartsWith("New Title", hit.GetProperty("jobs")[0].GetProperty("label").GetString(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/search/text", new { text = "abc", mode = "contains" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/search/candidates", new { filters = new { receivedTo = "9999-12-31" } })).StatusCode);
    }

    // ---- Phase 12: CSV export (doc 06 §4, §9) -------------------------------------------------------------

    private static async Task<(HttpResponseMessage Response, string Text)> ExportAsync(TestClient client, object body)
    {
        var resp = await client.PostAsync("/api/candidates/export", body);
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        var text = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            : System.Text.Encoding.UTF8.GetString(bytes);
        return (resp, text);
    }

    [Fact]
    public async Task Export_gives_the_search_as_neutralised_csv_with_contacts_and_is_audited()
    {
        var org = await _api.CreateOrgAsync();
        var other = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        var (_, plain) = await SeedAsync(org, new Person { Name = "Plain Exporter", Skills = ["Exportqux"], City = "Erbil", Email = "plain@example.test", Phone = "+9647500000001" });
        var (_, evil) = await SeedAsync(org, new Person { Name = "=HYPERLINK(\"http://x.test\",\"click\")", Skills = ["Exportqux"], Email = "evil@example.test" });
        await SeedAsync(org, new Person { Name = "Not Matching", Skills = ["Otherskill"] });
        var (_, foreign) = await SeedAsync(other, new Person { Name = "Foreign Exporter", Skills = ["Exportqux"], Email = "foreign@example.test" });
        await IndexAllAsync();

        var query = new { q = "", filters = new { skills = new[] { "Exportqux" } } };
        var (resp, csv) = await ExportAsync(admin.Client, query);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.StartsWith("text/csv", resp.Content.Headers.ContentType!.MediaType, StringComparison.Ordinal);
        Assert.Contains("attachment", resp.Content.Headers.ContentDisposition!.DispositionType, StringComparison.Ordinal);
        Assert.Contains("no-store", resp.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("\"Code\",\"Name\",\"Email\",\"Phone\",", lines[0], StringComparison.Ordinal);
        Assert.Equal(3, lines.Length);
        Assert.Contains(lines, l => l.StartsWith($"\"{plain}\",\"Plain Exporter\",\"plain@example.test\",\"'+9647500000001\",", StringComparison.Ordinal));
        // The formula is neutralised; every cell is quoted.
        Assert.Contains(lines, l => l.StartsWith($"\"{evil}\",\"'=HYPERLINK(", StringComparison.Ordinal));
        Assert.DoesNotContain(foreign, csv, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign@example.test", csv, StringComparison.Ordinal);

        // Recruiters export too, with contacts; hiring managers cannot.
        var (rResp, rCsv) = await ExportAsync(recruiter.Client, query);
        Assert.Equal(HttpStatusCode.OK, rResp.StatusCode);
        Assert.Contains("evil@example.test", rCsv, StringComparison.Ordinal);
        var (mResp, _) = await ExportAsync(manager.Client, query);
        Assert.Equal(HttpStatusCode.Forbidden, mResp.StatusCode);

        // Each export is audited with its size, never names or the query.
        var audits = await InOrgAsync(org, (db, _) => db.AuditLog.AsNoTracking().Where(a => a.OrgId == org && a.Action == AuditActions.CandidatesExported).ToListAsync());
        Assert.Equal(2, audits.Count);
        Assert.Equal([admin.Id, recruiter.Id], audits.OrderBy(a => a.At).Select(a => a.UserId!.Value).ToList());
        foreach (var a in audits)
        {
            var details = JsonNode.Parse(a.DetailsJson!)!;
            Assert.Equal(2, details["rows"]!.GetValue<int>());
            Assert.False(details["truncated"]!.GetValue<bool>());
            Assert.DoesNotContain("Exporter", a.DetailsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("Exportqux", a.DetailsJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Recruiter_exports_are_capped_at_500_rows_and_admin_exports_are_not()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        const int count = 507;
        await InOrgAsync(org, async (db, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < count; i++)
            {
                var seq = Interlocked.Increment(ref _seq) + 100_000;
                var c = new Candidate
                {
                    Id = Guid.CreateVersion7(), Code = Candidate.FormatCode(seq), CodeSeq = seq, FullName = $"Bulk Person {i}", Tags = ["capbulk"],
                    FirstSeenAt = now, LastSeenAt = now, TimesReceived = 1, CreatedAt = now, UpdatedAt = now,
                };
                db.Candidates.Add(c);
                db.SearchOutbox.Add(new SearchOutboxEntry { EntityId = c.Id, Op = SearchOp.Upsert, CreatedAt = now });
            }
            await db.SaveChangesAsync();
            return 0;
        });
        await IndexAllAsync();

        var query = new { q = "", filters = new { tags = new[] { "capbulk" } } };
        var (rResp, rCsv) = await ExportAsync(recruiter.Client, query);
        Assert.Equal(HttpStatusCode.OK, rResp.StatusCode);
        Assert.Equal(1 + 500, rCsv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal("500", rResp.Headers.GetValues("X-Export-Rows").Single());
        Assert.Equal(count.ToString(System.Globalization.CultureInfo.InvariantCulture), rResp.Headers.GetValues("X-Export-Total").Single());

        var (aResp, aCsv) = await ExportAsync(admin.Client, query);
        Assert.Equal(HttpStatusCode.OK, aResp.StatusCode);
        Assert.Equal(1 + count, aCsv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);

        // Many small exports cannot walk round the cap: 10 a day for a Recruiter (review B-L1); the 11th is refused.
        for (var i = 1; i < Api.Endpoints.ExportEndpoints.RecruiterMaxExportsPerDay; i++)
            Assert.Equal(HttpStatusCode.OK, (await ExportAsync(recruiter.Client, new { q = "Bulk Person 1" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await ExportAsync(recruiter.Client, query)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ExportAsync(admin.Client, query)).Response.StatusCode); // Admins are not limited

        var truncated = await InOrgAsync(org, (db, _) => db.AuditLog.AsNoTracking()
            .Where(a => a.OrgId == org && a.Action == AuditActions.CandidatesExported && a.UserId == recruiter.Id).OrderBy(a => a.At).Select(a => a.DetailsJson).FirstAsync());
        Assert.True(JsonNode.Parse(truncated!)!["truncated"]!.GetValue<bool>());
    }

    // ---- Phase 12: saved-search alerts (ADR 0020) -------------------------------------------------------

    [Fact]
    public async Task An_alerting_saved_search_counts_new_matches_until_opened_within_the_owners_scope()
    {
        var org = await _api.CreateOrgAsync();
        var job = await JobAsync(org, "Alert Lead");
        var otherJob = await JobAsync(org, "Alert Other");
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var manager = await _api.CreateUserAsync(org, Roles.HiringManager);
        await InOrgAsync(org, async (db, _) =>
        {
            db.UserJobAccess.Add(new UserJobAccess { UserId = manager.Id, JobId = job, GrantedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            return 0;
        });
        await SeedAsync(org, new Person { Name = "Old Alert", Skills = ["Alertqux"], Jobs = [job], LastSeen = DateTimeOffset.UtcNow.AddDays(-3) });
        var query = new { q = "", filters = new { skills = new[] { "Alertqux" } } };

        var created = await recruiter.Client.PostAsync("/api/search/saved", new { name = "Alerts", query, alert = true });
        await TestClient.EnsureAsync(created, HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await recruiter.Client.PostAsync("/api/search/saved", new { name = "Quiet", query });
        await TestClient.EnsureAsync(await manager.Client.PostAsync("/api/search/saved", new { name = "Mine", query, alert = true }), HttpStatusCode.Created);

        await SeedAsync(org, new Person { Name = "New Alert One", Skills = ["Alertqux"], Jobs = [otherJob] });
        await SeedAsync(org, new Person { Name = "New Alert Two", Skills = ["Alertqux"], Jobs = [job] });
        await IndexAllAsync();

        var list = (await recruiter.Client.GetJsonAsync("/api/search/saved")).EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!);
        Assert.Equal(2, list["Alerts"].GetProperty("newCount").GetInt32()); // the old one is not new
        Assert.True(list["Alerts"].GetProperty("alert").GetBoolean());
        Assert.Equal(JsonValueKind.Null, list["Quiet"].GetProperty("newCount").ValueKind);
        // A hiring manager's count stays within their jobs.
        var mine = Assert.Single((await manager.Client.GetJsonAsync("/api/search/saved")).EnumerateArray());
        Assert.Equal(1, mine.GetProperty("newCount").GetInt32());

        // Opening the search clears the count; only the owner can. (The index keeps whole seconds and counts the second
        // of opening as new, so a CV is never missed: open it in a later second than the seeded CVs.)
        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.Client.PostAsync($"/api/search/saved/{id}/seen")).StatusCode);
        await TestClient.EnsureAsync(await recruiter.Client.PostAsync($"/api/search/saved/{id}/seen"), HttpStatusCode.NoContent);
        var after = (await recruiter.Client.GetJsonAsync("/api/search/saved")).EnumerateArray().Single(x => x.GetProperty("name").GetString() == "Alerts");
        Assert.Equal(0, after.GetProperty("newCount").GetInt32());

        // At most SavedSearch.MaxAlertsPerUser alerts per user.
        for (var i = 1; i < Domain.Search.SavedSearch.MaxAlertsPerUser; i++)
            await TestClient.EnsureAsync(await recruiter.Client.PostAsync("/api/search/saved", new { name = $"A{i}", query, alert = true }), HttpStatusCode.Created);
        var tooMany = await recruiter.Client.PostAsync("/api/search/saved", new { name = "One too many", query, alert = true });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMany.StatusCode);
    }

    /// <summary>A zone where it is now about noon, so the digest (from 07:00 local) is due whenever the test runs.</summary>
    private static string NoonZone()
    {
        var k = 12 - DateTime.UtcNow.Hour; // -11 … +12 hours from UTC
        return k switch { 0 => "Etc/UTC", > 0 => $"Etc/GMT-{k}", _ => $"Etc/GMT+{-k}" };
    }

    [Fact]
    public async Task The_daily_digest_sends_counts_and_links_once_a_day_without_candidate_names()
    {
        var org = await _api.CreateOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        var idle = await _api.CreateUserAsync(org, Roles.Recruiter);
        var gone = await _api.CreateUserAsync(org, Roles.Recruiter);
        var query = new { q = "", filters = new { skills = new[] { "Digestqux" } } };
        Guid alertId = Guid.Empty;
        foreach (var (user, name) in new[] { (recruiter, "Digest <b>search</b>"), (idle, "Nothing new"), (gone, "Deactivated") })
        {
            var resp = await user.Client.PostAsync("/api/search/saved", new { name, query = user == idle ? (object)new { q = "", filters = new { skills = new[] { "Nomatchqux" } } } : query, alert = true });
            await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
            if (user == recruiter) alertId = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }
        var zone = NoonZone();
        await InOrgAsync(org, async (db, _) =>
        {
            // Alerts started ten minutes ago (the digest skips the last minute, which the index may not have yet).
            await db.SavedSearches.ExecuteUpdateAsync(u => u.SetProperty(x => x.AlertSince, DateTimeOffset.UtcNow.AddMinutes(-10)));
            await db.Users.Where(u => u.OrgId == org).ExecuteUpdateAsync(u => u.SetProperty(x => x.TimeZone, zone));
            await db.Users.Where(u => u.Id == gone.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false));
            return 0;
        });
        await SeedAsync(org, new Person { Name = "Secret Digestname", Skills = ["Digestqux"], LastSeen = DateTimeOffset.UtcNow.AddMinutes(-5) });
        await SeedAsync(org, new Person { Name = "Second Digestname", Skills = ["Digestqux"], LastSeen = DateTimeOffset.UtcNow.AddMinutes(-4) });
        await IndexAllAsync();

        Task<int> RunDigestAsync() => InOrgAsync(org, (_, sp) => sp.GetRequiredService<SavedSearchDigest>().RunAsync(default));
        Task<List<Domain.Messaging.SystemEmail>> DigestsAsync() => InOrgAsync(org, (db, _) =>
            db.SystemEmails.AsNoTracking().Where(e => e.OrgId == org && e.Kind == "saved_search_digest").ToListAsync());

        Assert.Equal(1, await RunDigestAsync());
        var mail = Assert.Single(await DigestsAsync());
        Assert.Equal(recruiter.Email, mail.ToAddress, ignoreCase: true);
        Assert.StartsWith("2 new candidates", mail.Subject, StringComparison.Ordinal);
        Assert.Contains("Digest <b>search</b>: 2 new candidates", mail.TextBody, StringComparison.Ordinal);
        Assert.Contains($"candidates?saved={alertId}", mail.TextBody, StringComparison.Ordinal);
        Assert.Contains("Digest &lt;b&gt;search&lt;/b&gt;", mail.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Digestname", mail.TextBody + mail.HtmlBody + mail.Subject, StringComparison.Ordinal);

        // Once a day: a second pass sends nothing; the next day only what arrived since.
        Assert.Equal(0, await RunDigestAsync());
        await InOrgAsync(org, (db, _) => db.SavedSearches.ExecuteUpdateAsync(u => u.SetProperty(x => x.AlertSentOn, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2))));
        Assert.Equal(0, await RunDigestAsync());
        Assert.Single(await DigestsAsync());
    }
}
