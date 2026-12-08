using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Demo;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// "Erase candidate" (doc 06 §8, rule 13): Admin + step-up + typed code; everything about the person goes (rows,
/// emails that carried only their CVs, file bytes, search entry), other people's data stays, and the erasure is
/// recorded by IDs and hashes so it is re-applied after a restore.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class ErasureTests : IDisposable
{
    private readonly TestApi _api;
    private readonly MemoryObjectStore _store = new();

    public ErasureTests(PostgresFixture pg) => _api = new TestApi(pg, services: s =>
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

    private Task<StageOutcome> RunFilesStageAsync(Guid org, Guid erasure) => InOrgAsync(org, (_, sp) =>
        sp.GetServices<IPipelineStage>().Single(s => s.Kind == PipelineKinds.ErasureFiles).RunAsync(erasure, PipelinePriority.Live, default));

    private static async Task StepUpAsync(SignedInUser u) => await TestClient.EnsureAsync(
        await u.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(u.Secret) }), HttpStatusCode.OK);

    private sealed record Person(Guid Candidate, string Code, Guid Document, byte[] File, byte[] Pdf, Guid Message);

    private async Task<(Guid Org, SignedInUser Admin, List<Person> People)> WorldAsync()
    {
        var org = await _api.CreateOrgAsync();
        Assert.True(await InOrgAsync(org, (_, sp) => ActivatorUtilities.CreateInstance<DemoSeeder>(sp).SeedAsync(4, seed: 9, default)));
        var people = await InOrgAsync(org, (db, _) => db.CvDocuments.AsNoTracking().Where(d => d.CandidateId != null).OrderBy(d => d.Id)
            .Join(db.Candidates, d => d.CandidateId, c => c.Id, (d, c) => new { d, c.Code })
            .Select(x => new
            {
                x.d.CandidateId, x.Code, x.d.Id, x.d.FileSha256, x.d.SanitizedPdfSha256,
                Message = db.Applications.Where(a => a.DocumentId == x.d.Id).Select(a => a.MessageId).First(),
            }).ToListAsync());
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        return (org, admin, [.. people.Select(p => new Person(p.CandidateId!.Value, p.Code, p.Id, p.FileSha256, p.SanitizedPdfSha256, p.Message))]);
    }

    private static Attachment AttachmentFor(Guid message, Person p) => new()
    {
        Id = Guid.CreateVersion7(), MessageId = message, ProviderAttachmentId = "att-" + Guid.NewGuid().ToString("N"), FileSha256 = p.File,
        FileName = "cv.pdf", DeclaredMime = "application/pdf", DeclaredSize = 1000, Status = AttachmentStatus.Extracted, DocumentId = p.Document,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Erasing_removes_the_person_everywhere_and_keeps_everyone_else()
    {
        var (org, admin, people) = await WorldAsync();
        var (target, other, duplicate) = (people[0], people[1], people[2]);
        // A duplicate merged into the target goes with it.
        Assert.Equal(CandidateEditError.None, await InOrgAsync(org, (_, sp) =>
            sp.GetRequiredService<CandidateMergeService>().MergeAsync(duplicate.Candidate, target.Candidate, admin.Id, default)));
        // An agency email carrying the target's and someone else's CV, and a copy of the target's own email from a
        // second mailbox; a note, and queued work about the target.
        var shared = Guid.Empty;
        await InOrgAsync(org, async (db, sp) =>
        {
            var source = await db.MailSources.Select(s => s.Id).FirstAsync();
            var agency = new MailMessage
            {
                Id = Guid.CreateVersion7(), SourceId = source, ProviderMessageId = "agency-1", ReceivedAt = DateTimeOffset.UtcNow,
                FromAddress = "agency@example.test", Subject = "Two CVs", AttachmentCount = 2, CreatedAt = DateTimeOffset.UtcNow,
            };
            shared = agency.Id;
            db.MailMessages.Add(agency);
            db.Attachments.AddRange(AttachmentFor(agency.Id, target), AttachmentFor(agency.Id, other));
            var original = await db.MailMessages.AsNoTracking().SingleAsync(m => m.Id == target.Message);
            db.MailMessages.Add(new MailMessage
            {
                Id = Guid.CreateVersion7(), SourceId = source, ProviderMessageId = "copy-" + original.ProviderMessageId, ReceivedAt = original.ReceivedAt,
                FromAddress = original.FromAddress, Subject = original.Subject, DuplicateOfId = original.Id, CreatedAt = DateTimeOffset.UtcNow,
            });
            db.CandidateNotes.Add(new CandidateNote { Id = Guid.CreateVersion7(), CandidateId = target.Candidate, AuthorId = admin.Id, Body = "Called", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            await sp.GetRequiredService<PipelineScheduler>().EnqueueAsync(PipelineKinds.CandidateProfile, target.Candidate, PipelinePriority.Live, default);
            return 0;
        });
        Assert.True(_store.Has(Application.Abstractions.Buckets.Clean, StoredFile.KeyFor(org, target.Pdf)));

        var url = $"/api/admin/candidates/{target.Candidate}/erase";
        var body = new { code = target.Code, reason = "CandidateRequest" };
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Client.PostAsync(url, body)).StatusCode); // step-up first
        await StepUpAsync(admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync(url, body with { code = other.Code })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync(url, body with { reason = "Because" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync(
            $"/api/admin/candidates/{duplicate.Candidate}/erase", body with { code = duplicate.Code })).StatusCode); // erase the survivor
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync(url, body)).StatusCode);
        await TestClient.EnsureAsync(await admin.Client.PostAsync(url, body with { code = " " + target.Code.ToLowerInvariant() }), HttpStatusCode.NoContent);

        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync($"/api/candidates/{target.Candidate}")).StatusCode);
        await InOrgAsync(org, async (db, _) =>
        {
            Guid[] gone = [target.Candidate, duplicate.Candidate];
            Assert.False(await db.Candidates.AnyAsync(c => gone.Contains(c.Id)));
            Assert.False(await db.CvDocuments.AnyAsync(d => d.CandidateId != null && gone.Contains(d.CandidateId.Value)));
            Assert.False(await db.CvDocuments.AnyAsync(d => d.Id == target.Document || d.Id == duplicate.Document));
            Assert.False(await db.Applications.AnyAsync(a => gone.Contains(a.CandidateId)));
            Assert.False(await db.CandidateIdentifiers.AnyAsync(i => gone.Contains(i.CandidateId)));
            Assert.False(await db.CandidateNotes.AnyAsync(n => gone.Contains(n.CandidateId)));
            Assert.False(await db.CandidateSkills.AnyAsync(s => gone.Contains(s.CandidateId)));
            Assert.False(await db.PipelineJobs.AnyAsync(j => j.EntityId == target.Candidate));
            // Their own emails and the copy are gone; the agency email stays with only the other person's CV.
            Assert.False(await db.MailMessages.AnyAsync(m => m.Id == target.Message || m.Id == duplicate.Message || m.DuplicateOfId == target.Message));
            Assert.True(await db.MailMessages.AnyAsync(m => m.Id == shared));
            Assert.Equal([other.Document], await db.Attachments.Where(a => a.MessageId == shared).Select(a => a.DocumentId!.Value).ToListAsync());
            Assert.False(await db.StoredFiles.AnyAsync(f => f.Sha256 == target.Pdf || f.Sha256 == target.File));
            // Everyone else is untouched.
            Assert.True(await db.Candidates.AnyAsync(c => c.Id == other.Candidate));
            Assert.True(await db.Applications.AnyAsync(a => a.CandidateId == other.Candidate));
            Assert.True(await db.StoredFiles.AnyAsync(f => f.Sha256 == other.Pdf));
            // The search entries go, and the erasure is recorded by IDs, codes and hashes only.
            Assert.True(await db.SearchOutbox.AnyAsync(o => o.EntityId == target.Candidate && o.Op == SearchOp.Delete));
            Assert.True(await db.SearchOutbox.AnyAsync(o => o.EntityId == duplicate.Candidate && o.Op == SearchOp.Delete));
            var entry = await db.ErasureLog.AsNoTracking().SingleAsync();
            Assert.Equal([target.Candidate, duplicate.Candidate], entry.CandidateIds);
            Assert.Equal([target.Code, duplicate.Code], entry.CandidateCodes);
            Assert.Contains(entry.FileSha256s, s => s.SequenceEqual(target.Pdf));
            Assert.Equal(3, entry.MessageIds.Length); // their two emails and the copy
            Assert.Equal(3, await db.ErasedMessages.CountAsync());
            Assert.Null(entry.FilesDeletedAt);
            Assert.True(await db.PipelineJobs.AnyAsync(j => j.Kind == PipelineKinds.ErasureFiles && j.EntityId == entry.Id));
            var audit = await db.AuditLog.AsNoTracking().SingleAsync(a => a.Action == AuditActions.CandidateErased && a.EntityId == target.Candidate.ToString());
            Assert.Contains(target.Code, audit.DetailsJson);
            Assert.Contains("CandidateRequest", audit.DetailsJson);
            Assert.DoesNotContain("@", audit.DetailsJson); // no email address
            return 0;
        });

        // The Worker deletes the bytes and writes the journal; the other person's file stays.
        var erasure = await InOrgAsync(org, (db, _) => db.ErasureLog.Select(e => e.Id).SingleAsync());
        Assert.True((await RunFilesStageAsync(org, erasure)).Completed);
        Assert.DoesNotContain(_store.AllKeys, k => k.Contains(Convert.ToHexStringLower(target.Pdf), StringComparison.Ordinal));
        Assert.True(_store.Has(Application.Abstractions.Buckets.Clean, StoredFile.KeyFor(org, other.Pdf)));
        var line = Assert.Single(File.ReadAllLines(_api.JournalPath));
        Assert.Contains(erasure.ToString(), line);
        Assert.DoesNotContain("@", line);
        Assert.NotNull(await InOrgAsync(org, (db, _) => db.ErasureLog.Select(e => e.FilesDeletedAt).SingleAsync()));
        Assert.True((await RunFilesStageAsync(org, erasure)).Completed); // idempotent: no second line
        Assert.Single(File.ReadAllLines(_api.JournalPath));
    }

    [Fact]
    public async Task Several_candidates_are_erased_at_once_and_a_security_risk_blocks_only_the_senders_chosen()
    {
        var (org, admin, people) = await WorldAsync();
        var (a, b, kept, duplicate) = (people[0], people[1], people[2], people[3]);
        // a's email came from an outside sender, who also has another email still on its way; b's came from a colleague
        // at the org's own domain, never offered for blocking. duplicate was merged into kept.
        var pending = Guid.CreateVersion7();
        await InOrgAsync(org, async (db, sp) =>
        {
            var source = await db.MailSources.FirstAsync();
            await db.MailMessages.Where(m => m.Id == a.Message).ExecuteUpdateAsync(u => u.SetProperty(m => m.FromAddress, "Sales@Vendor.example.test").SetProperty(m => m.Subject, "Price offer"));
            await db.MailMessages.Where(m => m.Id == b.Message).ExecuteUpdateAsync(u => u.SetProperty(m => m.FromAddress, "colleague@" + source.Address.Split('@')[1]));
            var later = new MailMessage
            {
                Id = Guid.CreateVersion7(), SourceId = source.Id, ProviderMessageId = "vendor-2", ReceivedAt = DateTimeOffset.UtcNow,
                FromAddress = "sales@vendor.example.test", Subject = "Second offer", AttachmentCount = 1, CreatedAt = DateTimeOffset.UtcNow,
            };
            db.MailMessages.Add(later);
            db.Attachments.Add(new Attachment
            {
                Id = pending, MessageId = later.Id, ProviderAttachmentId = "v2", FileName = "offer.pdf", DeclaredMime = "application/pdf", DeclaredSize = 10,
                Status = AttachmentStatus.Pending, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            await sp.GetRequiredService<PipelineScheduler>().EnqueueAsync(PipelineKinds.AttachmentFetch, pending, PipelinePriority.Live, default);
            return 0;
        });
        Assert.Equal(CandidateEditError.None, await InOrgAsync(org, (_, sp) =>
            sp.GetRequiredService<CandidateMergeService>().MergeAsync(duplicate.Candidate, kept.Candidate, admin.Id, default)));

        // The preview offers the outside sender only.
        var offered = await admin.Client.PostJsonAsync("/api/admin/candidates/erase-senders", new { ids = new[] { a.Candidate, b.Candidate } });
        var only = Assert.Single(offered.EnumerateArray());
        Assert.Equal("sales@vendor.example.test", only.GetProperty("address").GetString());

        const string url = "/api/admin/candidates/erase-bulk";
        var body = new { ids = new[] { a.Candidate, b.Candidate, duplicate.Candidate }, reason = "SecurityRisk", confirm = "3", block = new[] { "sales@vendor.example.test", "colleague@not-offered.example.test" } };
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync(url, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync("/api/admin/candidates/erase-senders", new { ids = new[] { a.Candidate } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Client.PostAsync(url, body)).StatusCode); // step-up first
        await StepUpAsync(admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync(url, body with { confirm = "2" })).StatusCode);
        var result = await admin.Client.PostJsonAsync(url, body);
        // The merged record is refused as on its page: its survivor (kept) is never erased in its place (review H1).
        Assert.Equal((2, 1, 1), (result.GetProperty("erased").GetInt32(), result.GetProperty("notErased").GetInt32(), result.GetProperty("blockedSenders").GetInt32()));
        var left = await InOrgAsync(org, (db, _) => db.Candidates.AsNoTracking().Select(c => c.Id).ToListAsync());
        Assert.Contains(kept.Candidate, left);
        Assert.Contains(duplicate.Candidate, left);
        Assert.DoesNotContain(a.Candidate, left);
        Assert.DoesNotContain(b.Candidate, left);

        // The sender's email still on its way is stopped, its queued work dropped.
        var stopped = await InOrgAsync(org, (db, _) => db.Attachments.AsNoTracking().SingleAsync(x => x.Id == pending));
        Assert.Equal((AttachmentStatus.Ignored, RejectReasons.BlockedSender), (stopped.Status, stopped.RejectReason));
        Assert.False(await InOrgAsync(org, (db, _) => db.PipelineJobs.AnyAsync(j => j.EntityId == pending && j.Status == PipelineJobStatus.Pending)));

        // The block list shows the sender and the email that caused it, with the erased person's own file only; unblock.
        var blocked = Assert.Single((await admin.Client.GetJsonAsync("/api/admin/blocked-senders")).EnumerateArray());
        Assert.Equal("sales@vendor.example.test", blocked.GetProperty("address").GetString());
        Assert.Equal("Price offer", blocked.GetProperty("causeSubject").GetString());
        Assert.Equal(a.Code, blocked.GetProperty("causeCandidateCode").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/blocked-senders")).StatusCode);
        await TestClient.EnsureAsync(await admin.Client.DeleteAsync($"/api/admin/blocked-senders/{blocked.GetProperty("id").GetGuid()}"), HttpStatusCode.NoContent);
        Assert.Empty((await admin.Client.GetJsonAsync("/api/admin/blocked-senders")).EnumerateArray());
        var audit = await InOrgAsync(org, (db, _) => db.AuditLog.AsNoTracking().Where(e => e.Action.StartsWith("mail.sender_")).ToListAsync());
        Assert.Equal(2, audit.Count);
        Assert.DoesNotContain(audit, e => (e.DetailsJson ?? "").Contains("vendor", StringComparison.OrdinalIgnoreCase)); // no address in the audit log

        // Security risk with nothing ticked, or another reason, blocks nobody.
        await InOrgAsync(org, (db, _) => db.MailMessages.Where(m => m.Id == kept.Message).ExecuteUpdateAsync(u => u.SetProperty(m => m.FromAddress, "x@vendor.example.test")));
        await admin.Client.PostJsonAsync(url, new { ids = new[] { kept.Candidate }, reason = "SecurityRisk", confirm = "1" });
        Assert.Empty((await admin.Client.GetJsonAsync("/api/admin/blocked-senders")).EnumerateArray());
    }

    [Fact]
    public async Task An_erasure_is_reapplied_from_the_journal_after_a_restore_of_an_older_backup()
    {
        var (org, admin, people) = await WorldAsync();
        var target = people[0];
        var pdf = _store.Get(Application.Abstractions.Buckets.Clean, StoredFile.KeyFor(org, target.Pdf));
        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/candidates/{target.Candidate}/erase",
            new { code = target.Code, reason = "NoLongerNeeded" }), HttpStatusCode.NoContent);
        var erasure = await InOrgAsync(org, (db, _) => db.ErasureLog.Select(e => e.Id).SingleAsync());
        Assert.True((await RunFilesStageAsync(org, erasure)).Completed);

        // A restore from a backup taken before the erasure: the person, their email and file are back, the log is not.
        await InOrgAsync(org, async (db, _) =>
        {
            await db.ErasureLog.ExecuteDeleteAsync();
            await db.ErasedMessages.ExecuteDeleteAsync();
            await db.PipelineJobs.Where(j => j.Kind == PipelineKinds.ErasureFiles).ExecuteDeleteAsync();
            var source = await db.MailSources.Select(s => s.Id).FirstAsync();
            db.Candidates.Add(new Candidate { Id = target.Candidate, Code = target.Code, CodeSeq = 9000, FullName = "Restored Person", FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            db.MailMessages.Add(new MailMessage { Id = target.Message, SourceId = source, ProviderMessageId = "restored", ReceivedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow });
            db.StoredFiles.Add(new StoredFile { Sha256 = target.Pdf, SizeBytes = pdf.LongLength, MimeDetected = "application/pdf", OriginalExt = "pdf", Tier = StorageTier.Clean, AvStatus = AvStatus.Clean, CreatedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });
        _store.Set(Application.Abstractions.Buckets.Clean, StoredFile.KeyFor(org, target.Pdf), pdf);
        // apply-erasures reads the journal kept outside the database.
        List<ErasureEntry> journal;
        using (var reader = new StreamReader(_api.JournalPath)) journal = await ErasureJournal.ReadAsync(reader, default);
        var entry = Assert.Single(journal);
        Assert.True(await InOrgAsync(org, (_, sp) => sp.GetRequiredService<CandidateEraser>().ReapplyAsync(entry, default)));

        await InOrgAsync(org, async (db, _) =>
        {
            Assert.False(await db.Candidates.AnyAsync(c => c.Id == target.Candidate));
            Assert.False(await db.MailMessages.AnyAsync(m => m.Id == target.Message));
            Assert.False(await db.StoredFiles.AnyAsync(f => f.Sha256 == target.Pdf));
            Assert.Equal(erasure, (await db.ErasureLog.AsNoTracking().SingleAsync()).Id);
            Assert.True(await db.ErasedMessages.AnyAsync());
            Assert.True(await db.AuditLog.AnyAsync(a => a.Action == AuditActions.ErasureReapplied));
            return 0;
        });
        Assert.True((await RunFilesStageAsync(org, erasure)).Completed);
        Assert.False(_store.Has(Application.Abstractions.Buckets.Clean, StoredFile.KeyFor(org, target.Pdf)));
        // Running it again finds nothing that came back.
        Assert.False(await InOrgAsync(org, (_, sp) => sp.GetRequiredService<CandidateEraser>().ReapplyAsync(entry, default)));
    }

    [Fact]
    public async Task A_reapply_keeps_a_later_submission_of_the_same_file()
    {
        // Review P11 L3: after an erasure the person applies again with the same file. A later re-apply (after a
        // restore) must not strip that new email of its attachment: a hash links an email to the erased person only
        // when it arrived before the erasure.
        var (org, admin, people) = await WorldAsync();
        var target = people[0];
        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/candidates/{target.Candidate}/erase",
            new { code = target.Code, reason = "NoLongerNeeded" }), HttpStatusCode.NoContent);
        var entry = await InOrgAsync(org, (db, _) => db.ErasureLog.AsNoTracking().SingleAsync());

        var later = Guid.CreateVersion7();
        await InOrgAsync(org, async (db, _) =>
        {
            var source = await db.MailSources.Select(s => s.Id).FirstAsync();
            db.MailMessages.Add(new MailMessage { Id = later, SourceId = source, ProviderMessageId = "applied-again", ReceivedAt = DateTimeOffset.UtcNow.AddMinutes(1), CreatedAt = DateTimeOffset.UtcNow });
            db.StoredFiles.Add(new StoredFile { Sha256 = target.File, SizeBytes = 1000, Tier = StorageTier.Quarantine, AvStatus = AvStatus.Clean, CreatedAt = DateTimeOffset.UtcNow });
            var again = AttachmentFor(later, target);
            again.DocumentId = null; // not processed yet
            db.Attachments.Add(again);
            return await db.SaveChangesAsync();
        });

        await InOrgAsync(org, (_, sp) => sp.GetRequiredService<CandidateEraser>().ReapplyAsync(entry, default));

        Assert.True(await InOrgAsync(org, (db, _) => db.MailMessages.AnyAsync(m => m.Id == later)));
        Assert.True(await InOrgAsync(org, (db, _) => db.Attachments.AnyAsync(a => a.MessageId == later)));
    }
}
