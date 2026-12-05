using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Demo;
using TalentReservoir.Infrastructure.Files;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 11 file lifecycle (doc 03 §8, ADR 0018): nightly archive to zstd with a read-back check, transparent
/// restore when a CV is opened, purge per policy (database rows kept), infected files after 90 days, and the
/// Admin → Storage report and policy.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class FileLifecycleTests : IDisposable
{
    private readonly TestApi _api;
    private readonly MemoryObjectStore _store = new();

    public FileLifecycleTests(PostgresFixture pg) => _api = new TestApi(pg, services: s =>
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

    private Task<bool> SweepAsync(Guid org) =>
        InOrgAsync(org, (_, sp) => sp.GetRequiredService<FileLifecycleSweep>().RunAsync(TimeSpan.FromMinutes(1), default));

    private Task<StoredFile> FileAsync(Guid org, byte[] sha) =>
        InOrgAsync(org, (db, _) => db.StoredFiles.AsNoTracking().SingleAsync(f => f.Sha256 == sha));

    private Task<int> AgeAsync(Guid org, byte[] sha, int months, int days = 0) => InOrgAsync(org, (db, _) =>
    {
        var at = DateTimeOffset.UtcNow.AddMonths(-months).AddDays(-days);
        return db.StoredFiles.Where(f => f.Sha256 == sha).ExecuteUpdateAsync(u => u.SetProperty(f => f.CreatedAt, at).SetProperty(f => f.AvScannedAt, at));
    });

    /// <summary>An original as the pipeline stores it: bytes in cv-quarantine, scanned with the given result.</summary>
    private async Task<byte[]> OriginalAsync(Guid org, AvStatus av = AvStatus.Clean, bool withBytes = true)
    {
        var bytes = RandomNumberGenerator.GetBytes(4000).Concat(new byte[60_000]).ToArray(); // compressible
        var sha = SHA256.HashData(bytes);
        var key = StoredFile.KeyFor(org, sha);
        if (withBytes) _store.Set(Buckets.Quarantine, key, bytes);
        await InOrgAsync(org, (db, _) =>
        {
            db.StoredFiles.Add(new StoredFile
            {
                Sha256 = sha, SizeBytes = bytes.LongLength, MimeDetected = "application/pdf", OriginalExt = "pdf", Tier = StorageTier.Quarantine,
                ObjectKey = key, AvStatus = av, AvSignature = av == AvStatus.Infected ? "Eicar-Test-Signature" : null,
                AvScannedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow,
            });
            return db.SaveChangesAsync();
        });
        return sha;
    }

    private async Task<(Guid Org, SignedInUser Admin, List<(Guid Candidate, Guid Document, byte[] Pdf)> Docs)> WorldAsync()
    {
        var org = await _api.CreateOrgAsync();
        Assert.True(await InOrgAsync(org, (_, sp) => ActivatorUtilities.CreateInstance<DemoSeeder>(sp).SeedAsync(4, seed: 5, default)));
        var docs = await InOrgAsync(org, (db, _) => db.CvDocuments.AsNoTracking().Where(d => d.CandidateId != null)
            .OrderBy(d => d.Id).Select(d => new { d.CandidateId, d.Id, d.SanitizedPdfSha256 }).ToListAsync());
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        return (org, admin, [.. docs.Select(d => (d.CandidateId!.Value, d.Id, d.SanitizedPdfSha256))]);
    }

    [Fact]
    public async Task Old_files_are_archived_compressed_and_verified_and_still_open_transparently()
    {
        var (org, admin, docs) = await WorldAsync();
        var original = await OriginalAsync(org);
        await AgeAsync(org, original, 13);
        var (candidate, document, oldPdf) = docs[0];
        await AgeAsync(org, oldPdf, 25); // sanitized PDFs go at twice the age (doc 03 §8)
        var youngPdf = docs[1].Pdf;
        await AgeAsync(org, youngPdf, 13);
        var before = _store.Get(Buckets.Clean, StoredFile.KeyFor(org, oldPdf));

        Assert.True(await SweepAsync(org));

        var archived = await FileAsync(org, original);
        Assert.Equal(StorageTier.Archive, archived.Tier);
        Assert.Equal(StoredFile.KeyFor(org, original) + ".zst", archived.ObjectKey);
        Assert.NotNull(archived.ArchivedAt);
        Assert.True(archived.CompressedSizeBytes < archived.SizeBytes / 4);
        Assert.False(_store.Has(Buckets.Quarantine, StoredFile.KeyFor(org, original)));
        Assert.False(_store.Has(Buckets.Archive, archived.ObjectKey!)); // an original: never where the API can read it
        var packed = _store.Get(Buckets.ArchiveOriginals, archived.ObjectKey!);
        Assert.Equal(0xFD2FB528u, BitConverter.ToUInt32(packed, 0)); // a zstd frame
        Assert.Equal(original, SHA256.HashData(ArchiveCodec.Decompress(packed, archived.SizeBytes)));

        Assert.Equal(StorageTier.Archive, (await FileAsync(org, oldPdf)).Tier);
        Assert.False(_store.Has(Buckets.Clean, StoredFile.KeyFor(org, oldPdf)));
        Assert.Equal(StorageTier.Clean, (await FileAsync(org, youngPdf)).Tier);

        // Opening the archived CV streams the original bytes (no restore step); the view is audited as usual.
        var resp = await admin.Client.GetAsync($"/api/candidates/{candidate}/documents/{document}/pdf");
        await TestClient.EnsureAsync(resp, HttpStatusCode.OK);
        Assert.Equal(before, await resp.Content.ReadAsByteArrayAsync());

        // The report adds it up.
        var report = await admin.Client.GetJsonAsync("/api/admin/storage");
        var tier = report.GetProperty("tiers").EnumerateArray().Single(t => t.GetProperty("tier").GetString() == "Archive");
        Assert.Equal(2, tier.GetProperty("files").GetInt64());
        Assert.True(tier.GetProperty("storedBytes").GetInt64() < tier.GetProperty("originalBytes").GetInt64());
        Assert.True(report.GetProperty("savingsRatio").GetDouble() > 0);
        var lastRun = report.GetProperty("lastRun");
        Assert.Equal(2, lastRun.GetProperty("archived").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, lastRun.GetProperty("finishedAt").ValueKind);

        // Done for today: not due again until tomorrow, and a re-run changes nothing.
        var org1 = await InOrgAsync(org, (db, _) => db.Organizations.AsNoTracking().SingleAsync(o => o.Id == org));
        Assert.False(FileLifecycleDue.IsDue("UTC", org1.FileLifecycleRunOn, DateTimeOffset.UtcNow));
        Assert.True(await SweepAsync(org));
        Assert.Equal(StorageTier.Archive, (await FileAsync(org, original)).Tier);
        Assert.True(await InOrgAsync(org, (db, _) => db.AuditLog.AnyAsync(a => a.Action == AuditActions.FilesLifecycleRun)));
    }

    [Fact]
    public async Task An_archive_interrupted_after_the_hot_copy_went_finishes_from_the_archive_copy()
    {
        var (org, admin, docs) = await WorldAsync();
        var original = await OriginalAsync(org);
        await AgeAsync(org, original, 13);
        var file = await FileAsync(org, original);
        var bytes = _store.Get(Buckets.Quarantine, StoredFile.KeyFor(org, original));
        // A crash between deleting the hot copy and recording the tier.
        _store.Set(Buckets.ArchiveOriginals, StoredFile.KeyFor(org, original) + ".zst", ArchiveCodec.Compress(bytes));
        await _store.DeleteAsync(Buckets.Quarantine, StoredFile.KeyFor(org, original), default);

        // Reads already fall back to the archive copy.
        Assert.Equal(bytes, await InOrgAsync(org, (_, sp) => sp.GetRequiredService<FileStorage>().ReadAllAsync(file, default)));

        Assert.True(await SweepAsync(org));
        Assert.Equal(StorageTier.Archive, (await FileAsync(org, original)).Tier);
    }

    [Fact]
    public async Task Files_with_no_bytes_left_are_counted_and_never_block_the_pass()
    {
        var (org, admin, _) = await WorldAsync();
        var lost = await OriginalAsync(org, withBytes: false);
        await AgeAsync(org, lost, 13);
        Assert.True(await SweepAsync(org));
        Assert.Equal(StorageTier.Quarantine, (await FileAsync(org, lost)).Tier);
        var report = await admin.Client.GetJsonAsync("/api/admin/storage");
        Assert.Equal(1, report.GetProperty("lastRun").GetProperty("missing").GetInt32());
    }

    [Fact]
    public async Task Purging_removes_old_bytes_keeps_every_row_and_needs_step_up_to_turn_on()
    {
        var (org, admin, docs) = await WorldAsync();
        var original = await OriginalAsync(org);
        await AgeAsync(org, original, 40);
        var (candidate, document, pdf) = docs[0];
        await AgeAsync(org, pdf, 40);

        var policy = new { mode = "PurgeFiles", archiveAfterMonths = 12, purgeAfterMonths = 36, keepSanitizedPdfWhenPurging = true };
        var refused = await admin.Client.PutAsync("/api/admin/storage/lifecycle", policy);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var invalid = await admin.Client.PutAsync("/api/admin/storage/lifecycle", policy with { purgeAfterMonths = 6 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode); // purge before archive makes no sense
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(admin.Secret) }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/storage/lifecycle", policy), HttpStatusCode.OK);
        Assert.True(await InOrgAsync(org, (db, _) => db.AuditLog.AnyAsync(a => a.Action == AuditActions.FileLifecycleChanged)));

        // The Organization page cannot change it (it would skip the step-up).
        var orgView = await admin.Client.GetJsonAsync("/api/admin/organization");
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(orgView.GetProperty("settings").GetRawText())!;
        settings["fileLifecycle"] = JsonSerializer.SerializeToElement(new { mode = "KeepCompressed", archiveAfterMonths = 12, purgeAfterMonths = 36, keepSanitizedPdfWhenPurging = true });
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/organization", new { name = orgView.GetProperty("name").GetString(), settings }), HttpStatusCode.NoContent);
        var stored = await InOrgAsync(org, (db, _) => db.Organizations.AsNoTracking().Where(o => o.Id == org).Select(o => o.SettingsJson).SingleAsync());
        Assert.Equal(FileLifecycleMode.PurgeFiles, OrgSettings.FromJson(stored).FileLifecycle.Mode);

        Assert.True(await SweepAsync(org));

        var purged = await FileAsync(org, original);
        Assert.Equal(StorageTier.Purged, purged.Tier);
        Assert.NotNull(purged.PurgedAt);
        Assert.Null(purged.ObjectKey);
        Assert.DoesNotContain(_store.AllKeys, k => k.Contains(Convert.ToHexStringLower(original), StringComparison.Ordinal));
        // The sanitized PDF is kept (archived instead), and the candidate's data is all there.
        Assert.Equal(StorageTier.Archive, (await FileAsync(org, pdf)).Tier);
        var resp = await admin.Client.GetAsync($"/api/candidates/{candidate}/documents/{document}/pdf");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.True(await InOrgAsync(org, (db, _) => db.CvDocuments.AnyAsync(d => d.Id == document && d.TextContent != "")));
    }

    [Fact]
    public async Task The_nightly_pass_removes_branding_objects_nothing_shows_any_more()
    {
        var org = await _api.CreateOrgAsync();
        var old = DateTimeOffset.UtcNow.AddDays(-60);
        MediaAsset Asset(string seed, bool active, MediaStatus status, DateTimeOffset at)
        {
            var sha = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed));
            _store.Set(Buckets.MediaUploads, MediaAsset.QuarantineKey(org, sha), [1]);
            var result = status == MediaStatus.Ready ? MediaAsset.ResultKeyFor(org, sha) : null;
            if (result is not null) _store.Set(Buckets.Media, result, [2]);
            return new MediaAsset
            {
                Id = Guid.CreateVersion7(), Purpose = MediaPurpose.LogoLight, Status = status, SourceSha256 = sha, SourceContentType = "image/png",
                SourceSize = 1, ResultKey = result, Active = active, CreatedAt = at, ProcessedAt = at, NextAttemptAt = at,
            };
        }
        var current = Asset("current", true, MediaStatus.Ready, old);
        var replaced = Asset("replaced", false, MediaStatus.Ready, old);
        var recent = Asset("recent", false, MediaStatus.Ready, DateTimeOffset.UtcNow.AddDays(-2));
        var waiting = Asset("waiting", false, MediaStatus.Pending, DateTimeOffset.UtcNow);
        await InOrgAsync(org, (db, _) => { db.MediaAssets.AddRange(current, replaced, recent, waiting); return db.SaveChangesAsync(); });

        Assert.True(await SweepAsync(org));

        Assert.True(_store.Has(Buckets.Media, current.ResultKey!));
        Assert.False(_store.Has(Buckets.Media, replaced.ResultKey!));
        Assert.True(_store.Has(Buckets.Media, recent.ResultKey!)); // replaced only two days ago
        Assert.False(_store.Has(Buckets.MediaUploads, MediaAsset.QuarantineKey(org, current.SourceSha256)));
        Assert.True(_store.Has(Buckets.MediaUploads, MediaAsset.QuarantineKey(org, waiting.SourceSha256))); // still to be processed
        Assert.Equal(4, await InOrgAsync(org, (db, _) => db.MediaAssets.CountAsync())); // rows stay
    }

    [Fact]
    public async Task The_nightly_pass_removes_cv_objects_no_row_accounts_for()
    {
        var (org, _, docs) = await WorldAsync();
        var kept = await OriginalAsync(org);
        var keptKey = StoredFile.KeyFor(org, kept);
        _store.Age(Buckets.Quarantine, keptKey, TimeSpan.FromDays(5));
        // A sanitized PDF written by a stage that then failed (its candidate was erased): bytes, no row.
        var orphan = StoredFile.KeyFor(org, SHA256.HashData("orphan"u8));
        _store.Set(Buckets.Clean, orphan, [1]);
        _store.Age(Buckets.Clean, orphan, TimeSpan.FromDays(2));
        var archivedOrphan = StoredFile.KeyFor(org, SHA256.HashData("archived orphan"u8)) + ArchiveCodec.Suffix;
        _store.Set(Buckets.ArchiveOriginals, archivedOrphan, [1]);
        _store.Age(Buckets.ArchiveOriginals, archivedOrphan, TimeSpan.FromDays(2));
        var inFlight = StoredFile.KeyFor(org, SHA256.HashData("in flight"u8)); // written a moment ago, row not committed yet
        _store.Set(Buckets.Clean, inFlight, [1]);
        var otherOrg = StoredFile.KeyFor(Guid.NewGuid(), SHA256.HashData("other org"u8));
        _store.Set(Buckets.Clean, otherOrg, [1]);
        _store.Age(Buckets.Clean, otherOrg, TimeSpan.FromDays(2));

        Assert.True(await SweepAsync(org));

        Assert.True(_store.Has(Buckets.Quarantine, keptKey));
        Assert.True(_store.Has(Buckets.Clean, StoredFile.KeyFor(org, docs[0].Pdf)));
        Assert.False(_store.Has(Buckets.Clean, orphan));
        Assert.False(_store.Has(Buckets.ArchiveOriginals, archivedOrphan));
        Assert.True(_store.Has(Buckets.Clean, inFlight));
        Assert.True(_store.Has(Buckets.Clean, otherOrg)); // only this org's prefix is swept
        Assert.True(await InOrgAsync(org, (db, _) => db.AuditLog.AnyAsync(a => a.Action == AuditActions.FilesOrphansRemoved)));
    }

    [Fact]
    public async Task The_orphan_sweep_deletes_nothing_when_most_objects_look_orphaned()
    {
        // A database restored from an older dump next to newer files: everything looks orphaned. The sweep must not
        // turn that into data loss (re-review L-B).
        var (org, _, _) = await WorldAsync();
        var keys = Enumerable.Range(0, FileOrphanSweep.MinLimit + 1)
            .Select(i => StoredFile.KeyFor(org, SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"lost row {i}")))).ToList();
        foreach (var key in keys)
        {
            _store.Set(Buckets.Clean, key, [1]);
            _store.Age(Buckets.Clean, key, TimeSpan.FromDays(2));
        }

        Assert.True(await SweepAsync(org));

        Assert.All(keys, k => Assert.True(_store.Has(Buckets.Clean, k)));
        Assert.False(await InOrgAsync(org, (db, _) => db.AuditLog.AnyAsync(a => a.Action == AuditActions.FilesOrphansRemoved)));
    }

    [Fact]
    public async Task Infected_files_are_purged_90_days_after_detection_in_any_mode()
    {
        var (org, _, _) = await WorldAsync();
        var old = await OriginalAsync(org, AvStatus.Infected);
        await AgeAsync(org, old, 0, days: 91);
        var recent = await OriginalAsync(org, AvStatus.Infected);
        await AgeAsync(org, recent, 0, days: 30);

        Assert.True(await SweepAsync(org));

        var gone = await FileAsync(org, old);
        Assert.Equal(StorageTier.Purged, gone.Tier);
        Assert.Equal("Eicar-Test-Signature", gone.AvSignature); // metadata kept
        Assert.False(_store.Has(Buckets.Quarantine, StoredFile.KeyFor(org, old)));
        Assert.Equal(StorageTier.Quarantine, (await FileAsync(org, recent)).Tier);
        Assert.True(_store.Has(Buckets.Quarantine, StoredFile.KeyFor(org, recent)));
    }

    [Fact]
    public async Task Only_admins_see_storage()
    {
        var (org, _, _) = await WorldAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/storage")).StatusCode);
    }
}
