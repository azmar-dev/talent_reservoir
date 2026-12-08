using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Search;
using Xunit.Abstractions;

namespace TalentReservoir.IntegrationTests;

/// <summary>Runs only with TALENT_RESERVOIR_SEARCH_BENCH=1 (it seeds 100k candidates and takes several minutes).</summary>
public sealed class BenchFactAttribute : FactAttribute
{
    public BenchFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TALENT_RESERVOIR_SEARCH_BENCH") != "1")
            Skip = "Set TALENT_RESERVOIR_SEARCH_BENCH=1 (optionally _COUNT, default 100000) to run the search benchmark.";
    }
}

/// <summary>
/// SearchBench (doc 05 §1 and §8, Phase 11): 100k synthetic candidates in Postgres, a full reindex through the
/// production reindexer, then 1,000 random searches through the real API pipeline (cookie auth, antiforgery,
/// tenant and role scoping, CandidateSearch) against a real Meilisearch. Reports p50/p95/p99 and asserts the targets.
/// The API runs in-process (no LAN hop and no Caddy): on the server add a LAN round trip, about 1 ms.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class SearchBenchTests : IClassFixture<MeiliFixture>, IDisposable
{
    private const int Queries = 1000;
    private const int FacetQueries = 200;
    private const int Warmup = 50;
    private readonly TestApi _api;
    private readonly ITestOutputHelper _out;

    public SearchBenchTests(PostgresFixture pg, MeiliFixture meili, ITestOutputHelper output)
    {
        _out = output;
        _api = new TestApi(pg, meili: meili, services: s => s.AddThreatPipeline(PipelineSettings.Default));
    }

    public void Dispose() => _api.Dispose();

    // ---- synthetic vocabulary (generic; no real people or organizations) -------------------------------------

    private static readonly string[] SkillRoots =
    [
        "Accounting", "IFRS", "Auditing", "Payroll", "Budgeting", "SQL", "Python", "C#", "JavaScript", "TypeScript", "React", "Docker",
        "Kubernetes", "Linux", "Networking", "Cisco", "Firewalls", "AutoCAD", "Revit", "Project Management", "Procurement", "Logistics",
        "Supply Chain", "Customer Service", "Sales", "Marketing", "SEO", "Copywriting", "Translation", "Teaching", "Nursing", "Pharmacy",
        "Laboratory", "Quality Control", "HSE", "Welding", "Electrical", "Mechanical", "HVAC", "Piping", "Drilling", "Geology",
        "Data Analysis", "Power BI", "Excel", "Recruitment", "Training", "Negotiation", "Leadership", "Public Speaking",
    ];

    private static readonly string[] Levels = ["", " Basics", " Advanced"];

    private static readonly string[] Titles =
    [
        "Accountant", "Senior Accountant", "Financial Analyst", "Auditor", "Software Engineer", "Frontend Developer", "Backend Developer",
        "DevOps Engineer", "Network Engineer", "System Administrator", "Civil Engineer", "Site Engineer", "Mechanical Engineer",
        "Electrical Engineer", "Project Manager", "Procurement Officer", "Logistics Coordinator", "Storekeeper", "Sales Representative",
        "Marketing Specialist", "HR Officer", "Recruiter", "Translator", "Teacher", "Nurse", "Pharmacist", "Lab Technician",
        "QA/QC Inspector", "HSE Officer", "Welder", "Electrician", "Driller", "Geologist", "Data Analyst", "Customer Service Agent",
        "Administrative Assistant", "Office Manager", "Driver", "Security Guard", "Chef",
    ];

    private static readonly string[] Cities =
    [
        "Northport", "Eastvale", "Westbrook", "Southfield", "Riverton", "Lakeside", "Hillcrest", "Stonebridge", "Fairhaven", "Brookdale",
        "Mapleton", "Oakridge", "Pinecrest", "Cedarville", "Elmwood", "Ashford", "Kingsbury", "Bayview", "Clearwater", "Greenfield",
    ];

    private static readonly string[] Languages = ["English", "Arabic", "Kurdish", "Turkish", "Persian", "French", "German", "Spanish"];
    private static readonly string[] Fields = ["Accounting", "Computer Science", "Civil Engineering", "Business", "Nursing", "Law", "Chemistry", "Education"];
    private static readonly string[] Given = ["Aram", "Dana", "Lana", "Karim", "Sara", "Omar", "Nina", "Rami", "Tara", "Zana", "Hana", "Yusuf", "Mira", "Dilan", "Rezan", "Sami"];
    private static readonly string[] Family = ["Ahmed", "Karimi", "Hassan", "Salem", "Nouri", "Rashid", "Faraj", "Jalal", "Bakr", "Qadir", "Aziz", "Hamid", "Tahir", "Saleh"];

    private static string Pick(Random r, string[] a) => a[r.Next(a.Length)];

    private static string Prefix(string s, int n) => s[..Math.Min(s.Length, n)];

    private static string[] SkillVocabulary() => [.. SkillRoots.SelectMany(s => Levels.Select(l => s + l))];

    // ---- seeding -------------------------------------------------------------------------------------------

    private Task<int> InOrgAsync(Guid org, Func<AppDbContext, Task> action) => _api.InScopeAsync<int>(async sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        var db = sp.GetRequiredService<AppDbContext>();
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        await action(db);
        return 0;
    });

    private async Task<Dictionary<string, Guid>> SkillsAsync(Guid org)
    {
        var now = DateTimeOffset.UtcNow;
        var map = SkillVocabulary().ToDictionary(s => s, _ => Guid.CreateVersion7(), StringComparer.Ordinal);
        await InOrgAsync(org, async db =>
        {
            db.Skills.AddRange(map.Select(kv => new Skill { Id = kv.Value, Name = kv.Key, CreatedAt = now }));
            await db.SaveChangesAsync();
        });
        return map;
    }

    private async Task SeedAsync(Guid org, int count, Dictionary<string, Guid> skills, int seed)
    {
        const int Batch = 2000;
        var r = new Random(seed);
        var names = skills.Keys.ToArray();
        var now = DateTimeOffset.UtcNow;
        for (var start = 0; start < count; start += Batch)
        {
            var n = Math.Min(Batch, count - start);
            await InOrgAsync(org, async db =>
            {
                // candidate → primary document and document → candidate: documents go in first, their back-link after.
                var links = new List<(CvDocument Document, Guid CandidateId)>(n);
                for (var i = 0; i < n; i++)
                {
                    var seq = start + i + 1;
                    var title = Pick(r, Titles);
                    var years = Math.Round((decimal)(r.NextDouble() * 30), 1);
                    var level = (EducationLevel)r.Next(1, 6);
                    var field = Pick(r, Fields);
                    var mine = Enumerable.Range(0, r.Next(3, 10)).Select(_ => names[r.Next(names.Length)]).Distinct(StringComparer.Ordinal).ToList();
                    var text = new StringBuilder(700)
                        .Append(CultureInfo.InvariantCulture, $"{title} with {years} years of experience in {string.Join(", ", mine)}. ")
                        .Append(CultureInfo.InvariantCulture, $"Holds a {level} degree in {field}. Based in {Pick(r, Cities)}. ")
                        .Append("Delivered projects on time, trained new staff, wrote reports for management and worked with suppliers and customers. ")
                        .Append("Comfortable with audits, budgets, schedules and documentation; references available on request.")
                        .ToString();
                    var sha = RandomNumberGenerator.GetBytes(32);
                    db.StoredFiles.Add(new StoredFile { Sha256 = sha, SizeBytes = 50_000, Tier = StorageTier.Clean, AvStatus = AvStatus.Clean, CreatedAt = now });
                    var document = new CvDocument
                    {
                        Id = Guid.CreateVersion7(), FileSha256 = sha, SanitizedPdfSha256 = sha, TextSha256 = RandomNumberGenerator.GetBytes(32),
                        TextNormalizedSha256 = RandomNumberGenerator.GetBytes(32), Kind = "pdf", PageCount = 2, PagesProcessed = 2, TextContent = text, CreatedAt = now, DocType = DocumentType.Cv,
                    };
                    db.CvDocuments.Add(document);
                    var seen = now.AddDays(-r.Next(0, 2000));
                    var candidate = new Candidate
                    {
                        Id = Guid.CreateVersion7(), Code = Candidate.FormatCode(seq), CodeSeq = seq, FullName = $"{Pick(r, Given)} {Pick(r, Family)} {Pick(r, Given)}",
                        Headline = $"{title} · {years} yrs", LocationCity = Pick(r, Cities), YearsExperience = years, HighestEducationLevel = level,
                        PrimaryDocumentId = document.Id, FirstSeenAt = seen, LastSeenAt = seen, TimesReceived = r.Next(1, 4), Status = CandidateStatus.Active,
                        Tags = r.Next(10) == 0 ? ["shortlist"] : [], CreatedAt = now, UpdatedAt = now, GeneralQualityScore = (short)r.Next(20, 100),
                    };
                    links.Add((document, candidate.Id));
                    db.Candidates.Add(candidate);
                    foreach (var s in mine) db.CandidateSkills.Add(new CandidateSkill { CandidateId = candidate.Id, SkillId = skills[s] });
                    db.CandidateExperience.Add(new CandidateExperience
                    {
                        Id = Guid.CreateVersion7(), CandidateId = candidate.Id, Ordinal = 0, Title = title, TitleNormalized = title.ToLowerInvariant(),
                        Company = "Example Co", IsCurrent = true,
                    });
                    db.CandidateEducation.Add(new CandidateEducation { Id = Guid.CreateVersion7(), CandidateId = candidate.Id, Level = level.ToString(), Field = field });
                    foreach (var l in new[] { Pick(r, Languages), Pick(r, Languages) }.Distinct(StringComparer.Ordinal))
                        db.CandidateLanguages.Add(new CandidateLanguage { CandidateId = candidate.Id, Language = l, Proficiency = "fluent" });
                }
                db.ChangeTracker.DetectChanges();
                await db.SaveChangesAsync();
                foreach (var (document, candidateId) in links) document.CandidateId = candidateId;
                db.ChangeTracker.DetectChanges();
                await db.SaveChangesAsync();
            });
        }
    }

    // ---- queries -------------------------------------------------------------------------------------------

    private static Dictionary<string, object> RandomQuery(Random r, string[] skills, bool facets)
    {
        // Mostly search-as-you-type prefixes of titles, skills and names, with or without filters.
        var q = r.Next(6) switch
        {
            0 => "",
            1 => Prefix(Pick(r, Titles), r.Next(3, 9)),
            2 => Pick(r, SkillRoots).ToLowerInvariant(),
            3 => Pick(r, Given)[..3].ToLowerInvariant(),
            4 => Pick(r, Titles).ToLowerInvariant().Replace('e', 'a'), // a typo
            _ => $"{Pick(r, Titles)} {Pick(r, SkillRoots)}".ToLowerInvariant(),
        };
        var filters = new Dictionary<string, object>(StringComparer.Ordinal);
        if (facets || r.Next(2) == 0)
        {
            if (r.Next(2) == 0) filters["skills"] = new[] { skills[r.Next(skills.Length)] };
            if (r.Next(3) == 0) filters["languages"] = new[] { Pick(r, Languages) };
            if (r.Next(3) == 0) filters["yearsMin"] = r.Next(0, 15);
            if (r.Next(4) == 0) filters["educationMinRank"] = r.Next(1, 5);
            if (r.Next(4) == 0) filters["cities"] = new[] { Pick(r, Cities) };
        }
        var body = new Dictionary<string, object>(StringComparer.Ordinal) { ["q"] = q, ["page"] = 1, ["pageSize"] = 25 };
        if (filters.Count > 0) body["filters"] = filters;
        if (facets) body["facets"] = new[] { "skills", "education_level", "languages", "location_city", "titles_normalized" };
        if (r.Next(4) == 0) body["sort"] = "last_seen_at:desc";
        return body;
    }

    private static double Pct(List<double> sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    private string Report(string name, List<double> values, double target)
    {
        values.Sort();
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{name,-34} p50 {Pct(values, .50),7:0.0} ms  p95 {Pct(values, .95),7:0.0} ms  p99 {Pct(values, .99),7:0.0} ms  (target p95 < {target} ms)");
        _out.WriteLine(line);
        return line;
    }

    [BenchFact]
    public async Task SearchBench_100k_candidates_meet_the_doc_05_targets()
    {
        var count = int.TryParse(Environment.GetEnvironmentVariable("TALENT_RESERVOIR_SEARCH_BENCH_COUNT"), out var c) && c > 0 ? c : 100_000;
        var lines = new List<string> { $"SearchBench: {count:N0} candidates, {Queries} searches, {FacetQueries} facet refreshes ({DateTimeOffset.UtcNow:u})" };
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var skills = await SkillsAsync(org);

        var clock = Stopwatch.StartNew();
        await SeedAsync(org, count, skills, seed: 11);
        lines.Add($"seeded in {clock.Elapsed.TotalSeconds:0} s");
        _out.WriteLine(lines[^1]);

        // Full reindex (the `reindex` command's work: new index, documents, swap).
        clock.Restart();
        var indexed = await _api.Factory.Services.GetRequiredService<SearchReindexer>().RebuildAllAsync(default);
        var reindex = clock.Elapsed;
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"full reindex: {indexed:N0} documents in {reindex.TotalSeconds:0.0} s (target < 600 s)"));
        _out.WriteLine(lines[^1]);
        await InOrgAsync(org, db => db.SearchOutbox.ExecuteDeleteAsync()); // the seed wrote none; keep the indexer loop idle

        var token = await user.Client.AntiforgeryTokenAsync();
        async Task<(double Wall, double Server)> SearchAsync(object body)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/search/candidates", UriKind.Relative)) { Content = JsonContent.Create(body) };
            req.Headers.Add("X-XSRF-TOKEN", token);
            var t = Stopwatch.GetTimestamp();
            using var resp = await user.Client.Http.SendAsync(req);
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
            var wall = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return (wall, json.GetProperty("processingTimeMs").GetDouble());
        }

        var r = new Random(7);
        var skillNames = skills.Keys.ToArray();
        for (var i = 0; i < Warmup; i++) await SearchAsync(RandomQuery(r, skillNames, facets: i % 2 == 0));

        List<double> server = [], api = [], facet = [];
        for (var i = 0; i < Queries; i++)
        {
            var (wall, ms) = await SearchAsync(RandomQuery(r, skillNames, facets: false));
            api.Add(wall);
            server.Add(ms);
        }
        for (var i = 0; i < FacetQueries; i++)
            facet.Add((await SearchAsync(RandomQuery(r, skillNames, facets: true))).Wall);

        // Freshness: a processed candidate (row + outbox entry, as the pipeline writes them) until the API finds it.
        using var cts = new CancellationTokenSource();
        var loop = _api.Factory.Services.GetRequiredService<SearchIndexer>().RunLoopAsync(cts.Token);
        List<double> fresh = [];
        try
        {
            for (var i = 0; i < 5; i++)
            {
                var code = Candidate.FormatCode(count + 100 + i);
                var t = Stopwatch.StartNew();
                await SeedProbeAsync(org, count + 100 + i);
                while (true)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/search/candidates", UriKind.Relative)) { Content = JsonContent.Create(new { q = code }) };
                    req.Headers.Add("X-XSRF-TOKEN", token);
                    using var resp = await user.Client.Http.SendAsync(req);
                    var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
                    if (json.GetProperty("total").GetInt32() == 1) break;
                    Assert.True(t.Elapsed < TimeSpan.FromSeconds(30), "The probe never became searchable.");
                    await Task.Delay(50);
                }
                fresh.Add(t.Elapsed.TotalMilliseconds);
            }
        }
        finally
        {
            await cts.CancelAsync();
            await loop;
        }

        lines.Add(Report("search-as-you-type, Meili server", server, 30));
        lines.Add(Report("search through the API (in-process)", api, 80));
        lines.Add(Report("facet refresh through the API", facet, 100));
        fresh.Sort();
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"index freshness: max {fresh[^1]:0} ms over {fresh.Count} probes (target < 5000 ms)"));
        _out.WriteLine(lines[^1]);
        var report = Path.Combine(Path.GetTempPath(), "talent-reservoir-searchbench.txt");
        await File.WriteAllLinesAsync(report, lines);
        _out.WriteLine($"report: {report}");

        Assert.True(Pct(server, .95) < 30, lines[^4]);
        Assert.True(Pct(api, .95) < 80, lines[^3]);
        Assert.True(Pct(facet, .95) < 100, lines[^2]);
        Assert.True(fresh[^1] < 5000, lines[^1]);
        Assert.True(reindex < TimeSpan.FromMinutes(10), $"Reindex took {reindex}.");
    }

    private Task<int> SeedProbeAsync(Guid org, int seq) => InOrgAsync(org, async db =>
    {
        var now = DateTimeOffset.UtcNow;
        var candidate = new Candidate
        {
            Id = Guid.CreateVersion7(), Code = Candidate.FormatCode(seq), CodeSeq = seq, FullName = "Freshness Probe", Headline = "Probe", FirstSeenAt = now,
            LastSeenAt = now, TimesReceived = 1, Status = CandidateStatus.Active, Tags = [], CreatedAt = now, UpdatedAt = now,
        };
        db.Candidates.Add(candidate);
        db.SearchOutbox.Add(new SearchOutboxEntry { EntityId = candidate.Id, Op = SearchOp.Upsert, CreatedAt = now });
        db.ChangeTracker.DetectChanges();
        await db.SaveChangesAsync();
    });
}
