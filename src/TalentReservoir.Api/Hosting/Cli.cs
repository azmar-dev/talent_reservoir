using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Logging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using TalentReservoir.Infrastructure.Storage;

namespace TalentReservoir.Api.Hosting;

/// <summary>
/// `talent-reservoir` commands run through the API image:
///   migrate                                   apply EF migrations as the owner role, then bootstrap object storage (idempotent)
///   init-org --name N --slug S --time-zone TZ [--phone-region CC]
///                                             create the first organization (doc 10 Phase 1)
///   create-admin --org SLUG --email E         print a one-time invite link for an administrator
///   reindex                                   queue a full search index rebuild (candidates_tmp, then swap; run by the Worker) and wait
///   apply-erasures [--journal FILE|-]         after a restore: re-apply every erasure in the database's erasure_log and in
///                                             the journal (a file, or - for stdin), so no erased person comes back (doc 06 §8)
///   verify-restore [--sample N]               after a restore: search index matches the database, no erased candidate is
///                                             back, and N sampled CV PDFs open with the right hash (exit 1 if not)
///   healthcheck                               container health probe: GET /health/live on localhost
/// Output meant for the operator (the invite link) goes to stdout, never to the logs.
/// </summary>
public static partial class Cli
{
    private static readonly string[] Commands = ["migrate", "healthcheck", "init-org", "create-admin", "reindex", "apply-erasures", "verify-restore", "seed-demo", "seed-backlog"];

    public static bool IsCommand(string[] args) => args.Length > 0 && Commands.Contains(args[0]);

    /// <param name="environment">Tests only: the host environment (otherwise from DOTNET_ENVIRONMENT).</param>
    public static async Task<int> RunAsync(string[] args, string? environment = null)
    {
        if (args[0] == "healthcheck")
            return await HealthcheckAsync();

        Dictionary<string, string> options;
        try { options = ParseOptions(args.Skip(1).ToArray()); }
        catch (ArgumentException e) { await Console.Error.WriteLineAsync(e.Message); return 2; }

        var builder = environment is null ? Host.CreateApplicationBuilder([]) : Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
        Serilog.SerilogServiceCollectionExtensions.AddSerilog(builder.Services, (_, c) => LoggingSetup.Configure(c, builder.Configuration, "cli"));
        // migrate runs before the key ring exists; the other commands use it (Identity services).
        var needsIdentity = args[0] != "migrate";
        builder.Services.AddTalentReservoirInfrastructure(builder.Configuration, builder.Environment, useDataProtection: needsIdentity);
        if (needsIdentity)
            builder.Services.AddTalentReservoirIdentity();
        if (args[0] == "apply-erasures")
            builder.Services.AddCandidates();
        if (args[0] is "seed-demo" or "seed-backlog") // synthetic data for local review only; never registered in the API or the Worker
        {
            builder.Services.AddJobs();
            builder.Services.AddCandidates();
            builder.Services.AddScoped<Infrastructure.Demo.DemoSeeder>();
        }
        using var host = builder.Build();

        try
        {
            return args[0] switch
            {
                "migrate" => await MigrateAsync(host),
                "init-org" => await InitOrgAsync(host, options),
                "create-admin" => await CreateAdminAsync(host, options),
                "reindex" => await ReindexAsync(host),
                "apply-erasures" => await ApplyErasuresAsync(host, options),
                "verify-restore" => await VerifyRestoreAsync(host, options),
                "seed-demo" => await SeedDemoAsync(host, options),
                "seed-backlog" => await SeedBacklogAsync(host, options),
                _ => 2,
            };
        }
        catch (CliException e)
        {
            await Console.Error.WriteLineAsync(e.Message);
            return 1;
        }
    }

    private static async Task<int> MigrateAsync(IHost host)
    {
        var logger = host.Services.GetRequiredService<ILogger<Program>>();
        var settings = host.Services.GetRequiredService<TalentReservoirSettings>();
        await using (var db = DependencyInjection.CreateOwnerContext(settings))
        {
            var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
            await db.Database.MigrateAsync();
            CliLog.Migrated(logger, pending.Count);
        }
        await host.Services.GetRequiredService<GarageBootstrapper>().RunAsync(CancellationToken.None);
        return 0;
    }

    /// <summary>
    /// Queues a full rebuild (into candidates_tmp, then a swap) for the Worker, which holds the Meili master key; the API
    /// container only has a search key (doc 05 §4). Waits for it and reports the outcome.
    /// </summary>
    private static async Task<int> ReindexAsync(IHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = await db.Organizations.AsNoTracking().OrderBy(o => o.Id).Select(o => o.Id).FirstOrDefaultAsync();
        if (org == Guid.Empty) throw new CliException("There is no organization yet, so there is nothing to index.");
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org); // the queue row needs an org; the job covers all
        var queuedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await ActivatorUtilities.CreateInstance<Infrastructure.Pipeline.PipelineScheduler>(scope.ServiceProvider)
            .EnqueueAsync(Domain.Pipeline.PipelineKinds.SearchRebuildAll, Guid.Empty, Domain.Pipeline.PipelinePriority.Live, CancellationToken.None);
        await Console.Out.WriteLineAsync("Full reindex queued: the Worker builds a new index and swaps it in. Waiting...");

        var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            var job = await db.PipelineJobs.AsNoTracking()
                .Where(j => j.Kind == Domain.Pipeline.PipelineKinds.SearchRebuildAll && j.EntityId == Guid.Empty)
                .OrderByDescending(j => j.CreatedAt).Select(j => new { j.Status, j.LastError, j.CreatedAt }).FirstOrDefaultAsync();
            if (job is null || job.CreatedAt < queuedAt.AddMinutes(-60)) continue;
            if (job.Status == Domain.Pipeline.PipelineJobStatus.Done)
            {
                await Console.Out.WriteLineAsync("Reindex finished.");
                return 0;
            }
            if (job.Status == Domain.Pipeline.PipelineJobStatus.Failed)
                throw new CliException("Reindex failed: " + (job.LastError ?? "see Admin → Pipeline."));
        }
        throw new CliException("Reindex is still running; follow it in Admin → Pipeline.");
    }

    /// <summary>
    /// Re-applies erasures after a restore (runbook): the union of the restored erasure_log and the journal, which can
    /// list erasures newer than the restored database. Run it before the Worker starts, then reindex.
    /// </summary>
    private static async Task<int> ApplyErasuresAsync(IHost host, Dictionary<string, string> o)
    {
        var entries = new Dictionary<Guid, Domain.Candidates.ErasureEntry>();
        if (o.GetValueOrDefault("journal") is { } path)
        {
            using TextReader reader = path == "-" ? new StreamReader(Console.OpenStandardInput())
                : File.Exists(path) ? new StreamReader(path) : throw new CliException($"--journal: {path} does not exist.");
            try
            {
                foreach (var e in await ErasureJournal.ReadAsync(reader, CancellationToken.None)) entries[e.Id] = e;
            }
            catch (InvalidDataException e) { throw new CliException(e.Message); }
        }
        var orgs = new List<Guid>();
        await using (var scope = host.Services.CreateAsyncScope())
            orgs = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Organizations.AsNoTracking().Select(x => x.Id).ToListAsync();
        foreach (var e in entries.Values.Where(e => !orgs.Contains(e.OrgId)))
            await Console.Error.WriteLineAsync($"Skipped erasure {e.Id}: its organization is not in this database.");

        int total = 0, cameBack = 0;
        foreach (var org in orgs)
        {
            List<Guid> logged;
            await using (var scope = host.Services.CreateAsyncScope())
            {
                scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
                logged = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ErasureLog.AsNoTracking().Select(e => e.Id).ToListAsync();
            }
            var work = entries.Values.Where(e => e.OrgId == org).Select(e => e)
                .Concat(logged.Where(id => !entries.ContainsKey(id)).Select(id => new Domain.Candidates.ErasureEntry { Id = id, OrgId = org }))
                .ToList();
            foreach (var entry in work)
            {
                await using var scope = host.Services.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
                total++;
                if (await scope.ServiceProvider.GetRequiredService<CandidateEraser>().ReapplyAsync(entry, CancellationToken.None)) cameBack++;
            }
        }
        await Console.Out.WriteLineAsync(
            $"{total} erasure(s) checked, {cameBack} had come back and were removed again. The Worker deletes the files; then run reindex.");
        return 0;
    }

    /// <summary>
    /// The checks of the restore test (doc 09 §4, runbook): per organization, the search index holds exactly the live
    /// candidates, no erased candidate came back, and sampled sanitized PDFs open with the bytes their hash promises.
    /// Prints counts only.
    /// </summary>
    private static async Task<int> VerifyRestoreAsync(IHost host, Dictionary<string, string> o)
    {
        var sample = o.TryGetValue("sample", out var n) && int.TryParse(n, out var parsed) && parsed is >= 0 and <= 10_000 ? parsed : 50;
        List<Guid> orgs;
        await using (var scope = host.Services.CreateAsyncScope())
            orgs = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Organizations.AsNoTracking().Select(x => x.Id).ToListAsync();
        if (orgs.Count == 0) throw new CliException("There is no organization in this database.");
        var failures = 0;
        foreach (var org in orgs)
        {
            await using var scope = host.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var live = await db.Candidates.CountAsync(c => c.MergedIntoId == null);

            // Facet counts are exact (the hit total is capped at SearchSchema.MaxTotalHits).
            var meili = scope.ServiceProvider.GetRequiredService<Infrastructure.Search.MeiliClient>();
            var answer = await meili.SearchAsync(Infrastructure.Search.SearchSchema.Index, new System.Text.Json.Nodes.JsonObject
            {
                ["q"] = "", ["limit"] = 0, ["filter"] = $"org_id = '{org}'", ["facets"] = new System.Text.Json.Nodes.JsonArray("org_id"),
            }, CancellationToken.None);
            var indexed = answer.TryGetProperty("facetDistribution", out var facets) && facets.TryGetProperty("org_id", out var byOrg)
                && byOrg.TryGetProperty(org.ToString(), out var count) ? count.GetInt32() : 0;

            var erasedIds = (await db.ErasureLog.AsNoTracking().Select(e => e.CandidateIds).ToListAsync()).SelectMany(x => x).ToList();
            var back = erasedIds.Count == 0 ? 0 : await db.Candidates.CountAsync(c => erasedIds.Contains(c.Id));

            var files = scope.ServiceProvider.GetRequiredService<Infrastructure.Files.FileStorage>();
            var picks = await db.CvDocuments.AsNoTracking()
                .Join(db.StoredFiles.AsNoTracking(), d => d.SanitizedPdfSha256, f => f.Sha256, (d, f) => f)
                .Where(f => f.Tier != Domain.Files.StorageTier.Purged)
                .OrderBy(f => EF.Functions.Random()).Take(sample).ToListAsync();
            int opened = 0, bad = 0;
            foreach (var f in picks)
            {
                try
                {
                    await using var obj = await files.OpenAsync(f, "application/pdf", CancellationToken.None);
                    if (obj is null) { bad++; continue; }
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    var hash = await sha.ComputeHashAsync(obj.Content);
                    if (hash.AsSpan().SequenceEqual(f.Sha256)) opened++; else bad++;
                }
                catch (Exception e) when (e is not OperationCanceledException) { bad++; }
            }

            var ok = indexed == live && back == 0 && bad == 0;
            if (!ok) failures++;
            await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"org {org}: candidates {live}, indexed {indexed}, erased back {back}, PDFs checked {opened}/{picks.Count} — {(ok ? "OK" : "FAIL")}"));
        }
        return failures == 0 ? 0 : 1;
    }

    private static async Task<int> InitOrgAsync(IHost host, Dictionary<string, string> o)
    {
        var name = Required(o, "name").Trim();
        var slug = Required(o, "slug").Trim().ToLowerInvariant();
        if (!SlugPattern().IsMatch(slug))
            throw new CliException("--slug: 2–40 characters, lowercase letters, digits and hyphens.");
        var settings = new OrgSettings
        {
            Branding = new BrandingSettings { DisplayName = name },
            DefaultTimeZone = Required(o, "time-zone"),
            DefaultPhoneRegion = o.GetValueOrDefault("phone-region")?.ToUpperInvariant(),
        };
        if (settings.Validate() is { Count: > 0 } errors)
            throw new CliException(string.Join(Environment.NewLine, errors.Select(e => $"{e.Key}: {e.Value}")));

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await db.Organizations.AnyAsync(x => x.Slug == slug))
            throw new CliException($"An organization with slug '{slug}' already exists.");
        var org = new Organization
        {
            Id = scope.ServiceProvider.GetRequiredService<IIdGenerator>().NewId(),
            Name = name,
            Slug = slug,
            SettingsJson = settings.ToJson(),
        };
        db.Organizations.Add(org);
        scope.ServiceProvider.GetRequiredService<AuditLog>().Record(AuditActions.OrganizationCreated, "organization", org.Id.ToString(),
            new { slug, source = "cli" }, orgId: org.Id);
        await db.SaveChangesAsync();
        await Console.Out.WriteLineAsync($"Organization '{slug}' created ({org.Id}). Next: create-admin --org {slug} --email <address>");
        return 0;
    }

    /// <summary>Synthetic candidates for local review and e2e tests (rule 8). Refused outside Development.</summary>
    private static async Task<int> SeedDemoAsync(IHost host, Dictionary<string, string> o)
    {
        if (!host.Services.GetRequiredService<IHostEnvironment>().IsDevelopment())
            throw new CliException("seed-demo runs only in the Development environment (local review), never on a server.");
        var slug = Required(o, "org").Trim().ToLowerInvariant();
        var count = o.TryGetValue("count", out var c) && int.TryParse(c, CultureInfo.InvariantCulture, out var n) ? n : 60;
        if (count is < 1 or > 2000) throw new CliException("--count: 1 to 2000.");
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(x => x.Slug == slug)
                  ?? throw new CliException($"No organization with slug '{slug}'. Run init-org first.");
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org.Id);
        var seeded = await scope.ServiceProvider.GetRequiredService<Infrastructure.Demo.DemoSeeder>().SeedAsync(count, seed: 7, CancellationToken.None);
        await Console.Out.WriteLineAsync(seeded
            ? $"Seeded {count} synthetic candidates and 3 demo jobs into '{slug}'. The Worker scores them and indexes them for search."
            : $"'{slug}' already has demo data; nothing added.");
        return 0;
    }

    /// <summary>A synthetic historical mailbox for Admin → Backlog (rule 8). Refused outside Development.</summary>
    private static async Task<int> SeedBacklogAsync(IHost host, Dictionary<string, string> o)
    {
        if (!host.Services.GetRequiredService<IHostEnvironment>().IsDevelopment())
            throw new CliException("seed-backlog runs only in the Development environment (local review), never on a server.");
        var slug = Required(o, "org").Trim().ToLowerInvariant();
        var count = o.TryGetValue("count", out var c) && int.TryParse(c, CultureInfo.InvariantCulture, out var n) ? n : 2000;
        if (count is < 1 or > 5000) throw new CliException("--count: 1 to 5000.");
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(x => x.Slug == slug)
                  ?? throw new CliException($"No organization with slug '{slug}'. Run init-org first.");
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org.Id);
        var seeded = await scope.ServiceProvider.GetRequiredService<Infrastructure.Demo.DemoSeeder>().SeedBacklogAsync(count, seed: 7, CancellationToken.None);
        await Console.Out.WriteLineAsync(seeded is { } added
            ? $"Seeded {added} synthetic historical emails (8 hidden jobs) into '{slug}'. Open Admin → Backlog to cluster and map them."
            : $"'{slug}' already has a synthetic historical mailbox; nothing added.");
        return 0;
    }

    private static async Task<int> CreateAdminAsync(IHost host, Dictionary<string, string> o)
    {
        var slug = Required(o, "org").Trim().ToLowerInvariant();
        var email = Required(o, "email").Trim();
        if (!email.Contains('@', StringComparison.Ordinal) || email.Length > 254)
            throw new CliException("--email: not a valid email address.");

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(x => x.Slug == slug)
                  ?? throw new CliException($"No organization with slug '{slug}'. Run init-org first.");
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org.Id);
        var result = await scope.ServiceProvider.GetRequiredService<InviteService>()
            .CreateAsync(email, Roles.Admin, null, CancellationToken.None, sendEmail: false);
        if (result.Error is { } error) throw new CliException(error);

        await Console.Out.WriteLineAsync($"""
            Administrator invite created. Open this single-use link within 24 hours (until {result.ExpiresAt:yyyy-MM-dd HH:mm} UTC):

              {result.Link}

            Treat it like a password: anyone with the link can claim the account.
            """);
        return 0;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                throw new ArgumentException($"Unexpected argument '{args[i]}'. Use --option value.");
            options[args[i][2..]] = args[++i];
        }
        return options;
    }

    private static string Required(Dictionary<string, string> o, string key) =>
        o.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : throw new CliException($"--{key} is required.");

    private static async Task<int> HealthcheckAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var resp = await http.GetAsync(new Uri("http://127.0.0.1:8080/health/live"));
            return resp.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException)
        {
            return 1;
        }
        catch (TaskCanceledException)
        {
            return 1;
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,39}$")]
    private static partial Regex SlugPattern();

    private sealed class CliException(string message) : Exception(message);
}

internal static partial class CliLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Database migrated ({Count} migration(s) applied).")]
    public static partial void Migrated(ILogger logger, int count);
}
