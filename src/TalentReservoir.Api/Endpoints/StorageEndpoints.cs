using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Files;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>Admin → Storage (doc 03 §8): bytes per tier, the savings from compression, and the file lifecycle policy.</summary>
public static class StorageEndpoints
{
    public static void MapStorageEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin/storage").WithTags("Storage").RequireAuthorization(Policies.Admin);
        admin.MapGet("", ReportAsync).Produces<StorageReport>().WithName("GetStorageReport");
        admin.MapPut("/lifecycle", UpdateLifecycleAsync).Validate<LifecycleRequest>().Produces<StorageReport>().WithName("UpdateFileLifecycle");
    }

    public sealed record TierUsage(string Tier, long Files, long OriginalBytes, long StoredBytes);

    public sealed record LifecycleView(string Mode, int ArchiveAfterMonths, int PurgeAfterMonths, bool KeepSanitizedPdfWhenPurging);

    public sealed record LastRunView(DateOnly RunOn, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int Archived, int Purged, int Missing, int Failed);

    public sealed record StorageReport(
        List<TierUsage> Tiers, long OriginalBytes, long StoredBytes, double SavingsRatio, LifecycleView Lifecycle, LastRunView? LastRun,
        string TimeZone);

    public sealed record LifecycleRequest(string Mode, int ArchiveAfterMonths, int PurgeAfterMonths, bool KeepSanitizedPdfWhenPurging);

    private static async Task<IResult> ReportAsync(AppDbContext db, ITenantContext tenant, CancellationToken ct) =>
        TypedResults.Ok(await BuildAsync(db, tenant, ct));

    private static async Task<StorageReport> BuildAsync(AppDbContext db, ITenantContext tenant, CancellationToken ct)
    {
        var rows = await db.StoredFiles.AsNoTracking().GroupBy(f => f.Tier).Select(g => new
        {
            Tier = g.Key,
            Files = g.LongCount(),
            Original = g.Sum(f => f.SizeBytes),
            Compressed = g.Sum(f => f.CompressedSizeBytes ?? 0),
        }).ToListAsync(ct);
        var tiers = Enum.GetValues<StorageTier>().Select(t =>
        {
            var r = rows.SingleOrDefault(x => x.Tier == t);
            var stored = t switch
            {
                StorageTier.Archive => r?.Compressed ?? 0,
                StorageTier.Purged => 0,
                _ => r?.Original ?? 0,
            };
            return new TierUsage(t.ToString(), r?.Files ?? 0, r?.Original ?? 0, stored);
        }).ToList();
        var original = tiers.Where(t => t.Tier != nameof(StorageTier.Purged)).Sum(t => t.OriginalBytes);
        var stored = tiers.Sum(t => t.StoredBytes);
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == tenant.OrgId, ct);
        var settings = OrgSettings.FromJson(org.SettingsJson);
        var p = settings.FileLifecycle;
        var run = FileLifecycleRun.FromJson(org.FileLifecycleLastRunJson);
        return new StorageReport(
            tiers, original, stored, original == 0 ? 0 : Math.Round(1 - (double)stored / original, 4),
            new LifecycleView(p.Mode.ToString(), p.ArchiveAfterMonths, p.PurgeAfterMonths, p.KeepSanitizedPdfWhenPurging),
            run is null ? null : new LastRunView(run.RunOn, run.StartedAt, run.FinishedAt, run.Archived, run.Purged, run.Missing, run.Failed),
            settings.DefaultTimeZone);
    }

    private static async Task<IResult> UpdateLifecycleAsync(LifecycleRequest req, AppDbContext db, ITenantContext tenant, AuditLog audit,
        IClock clock, HttpContext http, CancellationToken ct)
    {
        var next = new FileLifecycleSettings
        {
            Mode = Enum.Parse<FileLifecycleMode>(req.Mode),
            ArchiveAfterMonths = req.ArchiveAfterMonths,
            PurgeAfterMonths = req.PurgeAfterMonths,
            KeepSanitizedPdfWhenPurging = req.KeepSanitizedPdfWhenPurging,
        };
        var org = await db.Organizations.SingleAsync(o => o.Id == tenant.OrgId, ct);
        var settings = OrgSettings.FromJson(org.SettingsJson);
        var before = settings.FileLifecycle;
        var updated = settings with { FileLifecycle = next };
        var errors = updated.Validate().Where(e => e.Key.StartsWith("fileLifecycle.", StringComparison.Ordinal))
            .ToDictionary(e => e.Key["fileLifecycle.".Length..], e => new[] { e.Value });
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        // Anything that removes more file bytes than before needs a fresh password + 2FA check.
        if (PurgesMore(before, next) && AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        if (before != next)
        {
            org.SettingsJson = updated.ToJson();
            audit.Record(AuditActions.FileLifecycleChanged, "organization", org.Id.ToString(), new { before, after = next });
            await db.SaveChangesAsync(ct);
        }
        return TypedResults.Ok(await BuildAsync(db, tenant, ct));
    }

    internal static bool PurgesMore(FileLifecycleSettings before, FileLifecycleSettings next) =>
        next.Mode == FileLifecycleMode.PurgeFiles
        && (before.Mode != FileLifecycleMode.PurgeFiles
            || next.PurgeAfterMonths < before.PurgeAfterMonths
            || (before.KeepSanitizedPdfWhenPurging && !next.KeepSanitizedPdfWhenPurging));

    public sealed class LifecycleValidator : AbstractValidator<LifecycleRequest>
    {
        public LifecycleValidator()
        {
            RuleFor(x => x.Mode).Must(m => Enum.GetNames<FileLifecycleMode>().Contains(m, StringComparer.Ordinal)) // exact: no "A, B" lists
                .WithMessage("KeepCompressed or PurgeFiles.");
            RuleFor(x => x.ArchiveAfterMonths).InclusiveBetween(1, FileLifecycleSettings.MaxMonths);
            RuleFor(x => x.PurgeAfterMonths).InclusiveBetween(1, FileLifecycleSettings.MaxMonths);
        }
    }
}
