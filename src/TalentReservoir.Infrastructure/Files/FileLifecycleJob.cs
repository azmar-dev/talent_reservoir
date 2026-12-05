using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Files;

/// <summary>Counts of one night's pass, kept on the organization for Admin → Storage.</summary>
public sealed record FileLifecycleRun
{
    public DateOnly RunOn { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public int Archived { get; init; }
    public int Purged { get; init; }
    public int Missing { get; init; }
    public int Failed { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static FileLifecycleRun? FromJson(string? json) => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<FileLifecycleRun>(json, Json);
}

/// <summary>
/// Which organizations' nightly pass is due: from 02:00 in the org's time zone, once per local day (doc 03 §8).
/// Reads the organizations table only (not tenant-scoped); each org is then handled under its own tenant.
/// </summary>
public sealed class FileLifecycleDue(AppDbContext db, IClock clock)
{
    public static readonly TimeOnly StartsAt = new(2, 0);

    public async Task<List<Guid>> OrgsAsync(CancellationToken ct)
    {
        var orgs = await db.Organizations.AsNoTracking().Select(o => new { o.Id, o.SettingsJson, o.FileLifecycleRunOn }).ToListAsync(ct);
        return [.. orgs.Where(o => IsDue(OrgSettings.FromJson(o.SettingsJson).DefaultTimeZone, o.FileLifecycleRunOn, clock.UtcNow)).Select(o => o.Id)];
    }

    public static DateTime LocalNow(string timeZone, DateTimeOffset utcNow) =>
        TimeZoneInfo.ConvertTime(utcNow, TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var tz) ? tz : TimeZoneInfo.Utc).DateTime;

    public static bool IsDue(string timeZone, DateOnly? lastRunOn, DateTimeOffset utcNow)
    {
        var local = LocalNow(timeZone, utcNow);
        return TimeOnly.FromDateTime(local) >= StartsAt && (lastRunOn is null || lastRunOn < DateOnly.FromDateTime(local));
    }
}

/// <summary>
/// One org's nightly pass (under its tenant): archive old files, purge per policy and infected files after 90 days.
/// Works in batches within a time budget; the Worker calls again until the pass finishes for the day.
/// </summary>
public sealed partial class FileLifecycleSweep(
    AppDbContext db, ITenantContext tenant, FileStorage files, AuditLog audit, IClock clock, Pipeline.PipelineScheduler scheduler,
    Media.MediaOrphanSweep media, FileOrphanSweep orphans, ILogger<FileLifecycleSweep> logger)
{
    private const int Batch = 50;

    /// <returns>True when the pass finished for today (nothing left that it can do).</returns>
    public async Task<bool> RunAsync(TimeSpan budget, CancellationToken ct)
    {
        var org = await db.Organizations.SingleAsync(o => o.Id == tenant.OrgId, ct);
        var settings = OrgSettings.FromJson(org.SettingsJson);
        var policy = settings.FileLifecycle;
        var now = clock.UtcNow;
        var today = DateOnly.FromDateTime(FileLifecycleDue.LocalNow(settings.DefaultTimeZone, now));
        var run = FileLifecycleRun.FromJson(org.FileLifecycleLastRunJson) is { FinishedAt: null } open && open.RunOn == today
            ? open
            : new FileLifecycleRun { RunOn = today, StartedAt = now };

        var archiveBefore = now.AddMonths(-policy.ArchiveAfterMonths);
        var archiveSanitizedBefore = now.AddMonths(-policy.ArchiveAfterMonths * 2);
        var purgeBefore = now.AddMonths(-policy.PurgeAfterMonths);
        var infectedBefore = now - FileLifecycleRules.InfectedRetention;
        var purging = policy.Mode == FileLifecycleMode.PurgeFiles;
        var keepSanitized = policy.KeepSanitizedPdfWhenPurging;

        // Erasures whose byte deletion gave up (storage down for hours): try again (doc 06 §8).
        var pendingErasures = await db.ErasureLog.Where(e => e.FilesDeletedAt == null && e.ErasedAt < now.AddHours(-1)).Select(e => e.Id).ToListAsync(ct);
        foreach (var erasure in pendingErasures)
            await scheduler.EnqueueAsync(Domain.Pipeline.PipelineKinds.ErasureFiles, erasure, Domain.Pipeline.PipelinePriority.Live, ct);

        // Branding-image objects nothing shows any more (review Branding L7); once per pass, cheap and idempotent.
        // CV-file objects no row accounts for (security review P11 M4), e.g. a PDF written by a stage that then failed
        // because its candidate was erased meanwhile.
        if (run.Archived + run.Purged + run.Missing + run.Failed == 0)
        {
            await media.RunAsync(tenant.OrgId, ct);
            await orphans.RunAsync(tenant.OrgId, ct);
        }

        var skip = new List<byte[]>();
        var watch = Stopwatch.StartNew();
        var finished = false;
        while (watch.Elapsed < budget)
        {
            // Exactly the files FileLifecycleRules acts on, so each batch makes progress (done files drop out).
            var batch = await db.StoredFiles
                .Where(f => f.Tier != StorageTier.Purged && !skip.Contains(f.Sha256))
                .Select(f => new { File = f, Sanitized = db.CvDocuments.Any(d => d.SanitizedPdfSha256 == f.Sha256) })
                .Where(x => (x.File.AvStatus == AvStatus.Infected && (x.File.AvScannedAt ?? x.File.CreatedAt) <= infectedBefore)
                    || (x.File.AvStatus == AvStatus.Clean && purging && !(x.Sanitized && keepSanitized) && x.File.CreatedAt <= purgeBefore)
                    || (x.File.AvStatus == AvStatus.Clean && x.File.Tier != StorageTier.Archive
                        && x.File.CreatedAt <= (x.Sanitized ? archiveSanitizedBefore : archiveBefore)))
                .OrderBy(x => x.File.CreatedAt)
                .Take(Batch)
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                finished = true;
                break;
            }
            foreach (var item in batch)
            {
                if (watch.Elapsed >= budget) break;
                var file = item.File;
                try
                {
                    switch (FileLifecycleRules.Decide(file, item.Sanitized, policy, now))
                    {
                        case FileAction.Purge:
                            await files.PurgeAsync(file, ct);
                            run = run with { Purged = run.Purged + 1 };
                            break;
                        case FileAction.Archive when await files.ArchiveAsync(file, ct) == ArchiveOutcome.Missing:
                            skip.Add(file.Sha256);
                            run = run with { Missing = run.Missing + 1 };
                            Log.Missing(logger, Convert.ToHexStringLower(file.Sha256));
                            break;
                        case FileAction.Archive:
                            run = run with { Archived = run.Archived + 1 };
                            break;
                        default:
                            skip.Add(file.Sha256); // the query and the rule disagree: never loop on it
                            break;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    db.ChangeTracker.Clear();
                    skip.Add(file.Sha256);
                    run = run with { Failed = run.Failed + 1 };
                    Log.Failed(logger, Convert.ToHexStringLower(file.Sha256), e.GetType().Name);
                }
            }
            db.ChangeTracker.Clear();
        }

        org = await db.Organizations.SingleAsync(o => o.Id == tenant.OrgId, ct);
        if (finished)
        {
            run = run with { FinishedAt = clock.UtcNow };
            org.FileLifecycleRunOn = today;
            if (run.Purged > 0 || run.Archived > 0)
                audit.Record(AuditActions.FilesLifecycleRun, "organization", org.Id.ToString(),
                    new { run.Archived, run.Purged, run.Missing, run.Failed, mode = policy.Mode.ToString() });
        }
        org.FileLifecycleLastRunJson = run.ToJson();
        await db.SaveChangesAsync(ct);
        return finished;
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "File {Sha256} has no stored bytes to archive; skipped.")]
        public static partial void Missing(ILogger logger, string sha256);

        [LoggerMessage(Level = LogLevel.Warning, Message = "File lifecycle failed for {Sha256} ({Error}); retried tomorrow.")]
        public static partial void Failed(ILogger logger, string sha256, string error);
    }
}
