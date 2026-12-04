using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Media;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 4: the threat pipeline end to end with the real clamd and the real extractor container. The mailbox and
/// object storage are in memory. Fixtures are synthetic (tests/fixtures/cvs, rule 8); EICAR is built at run time.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class PipelineTests : IClassFixture<SandboxFixture>, IDisposable
{
    private readonly TestApi _api;
    private readonly FakeMailbox _mailbox = new();
    private readonly MemoryStore _store = new();
    private readonly RecordingScanner _scanner;
    private readonly RecordingExtractor _extractor;

    public PipelineTests(PostgresFixture pg, SandboxFixture sandbox)
    {
        var settings = new TalentReservoirSettings
        {
            MeiliUrl = new Uri("http://unused:7700"), S3Endpoint = new Uri("http://unused:3900"), S3Region = "garage",
            Clamd = sandbox.ClamdUri, ExtractorUrl = sandbox.ExtractorUri,
        };
        _scanner = new RecordingScanner(new ClamAvScanner(settings));
        _extractor = new RecordingExtractor(new ExtractorDocumentClient(new HttpClient { Timeout = ExtractorDocumentClient.Timeout }, settings));
        _api = new TestApi(pg, services: s =>
        {
            s.AddThreatPipeline(PipelineSettings.Default);
            s.RemoveAll<IMailSource>();
            s.AddSingleton<IMailSource>(_mailbox);
            s.RemoveAll<IObjectStore>();
            s.AddSingleton<IObjectStore>(_store);
            s.RemoveAll<IVirusScanner>();
            s.AddSingleton<IVirusScanner>(_scanner);
            s.RemoveAll<IDocumentExtractor>();
            s.AddSingleton<IDocumentExtractor>(_extractor);
        });
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(PostgresFixture.RepoRoot(), "tests", "fixtures", "cvs", name));

    /// <summary>The EICAR anti-virus test string, assembled at run time so no file in the repo trips a scanner.</summary>
    private static byte[] Eicar() => Encoding.ASCII.GetBytes(string.Concat(
        @"X5O!P%@AP[4\PZX54(P^)7CC)7}$", "EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*"));

    private sealed record Org(Guid Id, Guid SourceId);

    private async Task<Org> OrgAsync()
    {
        var orgId = await _api.CreateOrgAsync();
        var sourceId = await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(orgId);
            var db = sp.GetRequiredService<AppDbContext>();
            var source = new MailSource
            {
                Id = Guid.CreateVersion7(), OrgId = orgId, Name = "CVs", Kind = MailSourceKind.Graph, Address = "cv@example.test",
                Mode = MailSourceMode.Live, Enabled = true, TestStatus = MailSourceTestStatus.Succeeded, TenantId = "t", ClientId = "c",
            };
            source.ConfigEncrypted = sp.GetRequiredService<MailSourceSecrets>().Protect(orgId, source.Id, new MailSecret { ClientSecret = "s" });
            db.MailSources.Add(source);
            await db.SaveChangesAsync();
            return source.Id;
        });
        return new Org(orgId, sourceId);
    }

    /// <summary>A received message with the given attachments, queued for the pipeline like MailSyncer does.</summary>
    private async Task<Guid> ReceiveAsync(Org org, params (string Name, byte[] Bytes)[] files)
    {
        var providerId = "msg-" + Guid.NewGuid().ToString("N");
        _mailbox.Messages[providerId] = files.Select((f, i) =>
            (new RemoteAttachment($"att-{i}", f.Name, "application/octet-stream", f.Bytes.LongLength, false, false), f.Bytes)).ToList();
        return await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org.Id);
            var db = sp.GetRequiredService<AppDbContext>();
            var message = new MailMessage
            {
                Id = Guid.CreateVersion7(), SourceId = org.SourceId, ProviderMessageId = providerId, ReceivedAt = DateTimeOffset.UtcNow,
                Subject = "Application", AttachmentCount = files.Length, CreatedAt = DateTimeOffset.UtcNow,
            };
            db.MailMessages.Add(message);
            await db.SaveChangesAsync();
            await sp.GetRequiredService<PipelineScheduler>().EnqueueAsync(PipelineKinds.MessageAttachments, message.Id, PipelinePriority.Live, default);
            return message.Id;
        });
    }

    /// <summary>Runs every stage until no job is due (what the Worker's PipelineService does continuously).</summary>
    private async Task DrainAsync()
    {
        var runner = _api.Factory.Services.GetRequiredService<PipelineRunner>();
        for (var round = 0; round < 50; round++)
        {
            var worked = false;
            foreach (var kind in PipelineKinds.All)
                while (await runner.RunNextAsync(kind, "test", default)) worked = true;
            if (!worked) return;
        }
        throw new InvalidOperationException("The pipeline did not settle.");
    }

    private Task<T> InOrgAsync<T>(Guid org, Func<AppDbContext, Task<T>> query) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return query(sp.GetRequiredService<AppDbContext>());
    });

    private Task<List<Attachment>> AttachmentsAsync(Org org, Guid message) =>
        InOrgAsync(org.Id, db => db.Attachments.AsNoTracking().Where(a => a.MessageId == message).OrderBy(a => a.ProviderAttachmentId).ToListAsync());

    private async Task<Attachment> SingleAsync(Org org, Guid message) => Assert.Single(await AttachmentsAsync(org, message));

    // ---- acceptance ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_clean_pdf_is_scanned_extracted_and_stored_as_a_sanitized_pdf()
    {
        var org = await OrgAsync();
        var original = Fixture("cv-text.pdf");
        var message = await ReceiveAsync(org, ("Robin CV.pdf", original));
        await DrainAsync();

        var attachment = await SingleAsync(org, message);
        Assert.Equal(AttachmentStatus.Resolved, attachment.Status);
        Assert.Equal("pdf", StoredFile.ExtensionOf(attachment.FileName));
        var document = await InOrgAsync(org.Id, db => db.CvDocuments.AsNoTracking().SingleAsync(d => d.Id == attachment.DocumentId));
        Assert.Contains("Senior Accountant", document.TextContent, StringComparison.Ordinal);
        Assert.Equal("pdf", document.Kind);
        Assert.Equal("en", document.Language);
        Assert.False(document.OcrUsed);
        Assert.NotEqual(0, document.Simhash);

        var file = await InOrgAsync(org.Id, db => db.StoredFiles.AsNoTracking().SingleAsync(f => f.Sha256 == attachment.FileSha256));
        Assert.Equal(AvStatus.Clean, file.AvStatus);
        Assert.Equal(StorageTier.Quarantine, file.Tier); // the original stays in quarantine (doc 03 §3.5)
        Assert.True(_store.Has(Buckets.Quarantine, StoredFile.KeyFor(org.Id, attachment.FileSha256!)));
        var sanitized = _store.Get(Buckets.Clean, StoredFile.KeyFor(org.Id, document.SanitizedPdfSha256));
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(sanitized, 0, 5), StringComparison.Ordinal);
        Assert.NotEqual(original, sanitized);
    }

    [Fact]
    public async Task Eicar_is_detected_quarantined_alerted_and_never_reaches_the_extractor()
    {
        var org = await OrgAsync();
        var eicar = Eicar();
        var message = await ReceiveAsync(org, ("cv.hta", eicar));
        await DrainAsync();

        var attachment = await SingleAsync(org, message);
        Assert.Equal(AttachmentStatus.Infected, attachment.Status);
        Assert.Equal("txt", (await InOrgAsync(org.Id, db => db.StoredFiles.AsNoTracking().SingleAsync(f => f.Sha256 == attachment.FileSha256))).OriginalExt);
        Assert.Contains("Eicar", attachment.Error, StringComparison.OrdinalIgnoreCase);
        var file = await InOrgAsync(org.Id, db => db.StoredFiles.AsNoTracking().SingleAsync(f => f.Sha256 == attachment.FileSha256));
        Assert.Equal(AvStatus.Infected, file.AvStatus);
        Assert.Contains("Eicar", file.AvSignature, StringComparison.OrdinalIgnoreCase);
        Assert.True(_store.Has(Buckets.Quarantine, StoredFile.KeyFor(org.Id, attachment.FileSha256!))); // kept for admins, never served
        Assert.DoesNotContain(_extractor.Seen, b => b.AsSpan().SequenceEqual(eicar));
        Assert.DoesNotContain(_store.Keys(Buckets.Clean), k => k.Contains(org.Id.ToString(), StringComparison.Ordinal));
        Assert.True(await InOrgAsync(org.Id, db => db.AuditLog.AnyAsync(a => a.Action == AuditActions.FileInfected && a.EntityId == attachment.Id.ToString())));

        // The same bytes again: caught from the stored verdict, still never extracted.
        var again = await ReceiveAsync(org, ("other.txt", eicar));
        await DrainAsync();
        Assert.Equal(AttachmentStatus.Infected, (await SingleAsync(org, again)).Status);
        Assert.DoesNotContain(_extractor.Seen, b => b.AsSpan().SequenceEqual(eicar));
    }

    [Fact]
    public async Task A_docm_is_rejected_as_macro_enabled()
    {
        var org = await OrgAsync();
        var message = await ReceiveAsync(org, ("cv.docm", Fixture("cv.docm")));
        await DrainAsync();

        var attachment = await SingleAsync(org, message);
        Assert.Equal(AttachmentStatus.Rejected, attachment.Status);
        Assert.Equal(RejectReasons.MacroEnabled, attachment.RejectReason);
        Assert.Null(attachment.DocumentId);
    }

    [Fact]
    public async Task A_scanned_pdf_gets_ocr_text()
    {
        var org = await OrgAsync();
        var message = await ReceiveAsync(org, ("scan.pdf", Fixture("cv-scanned.pdf")));
        await DrainAsync();

        var attachment = await SingleAsync(org, message);
        Assert.Equal(AttachmentStatus.Resolved, attachment.Status);
        var document = await InOrgAsync(org.Id, db => db.CvDocuments.AsNoTracking().SingleAsync(d => d.Id == attachment.DocumentId));
        Assert.True(document.OcrUsed);
        Assert.Contains("accountant", document.TextContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_sanitized_pdf_carries_no_javascript_attachments_or_links()
    {
        var org = await OrgAsync();
        var crafted = Fixture("cv-crafted.pdf");
        Assert.Contains("/JavaScript", Encoding.Latin1.GetString(crafted), StringComparison.Ordinal); // the fixture really has them
        var message = await ReceiveAsync(org, ("cv.pdf", crafted));
        await DrainAsync();

        var attachment = await SingleAsync(org, message);
        Assert.Equal(AttachmentStatus.Resolved, attachment.Status);
        var document = await InOrgAsync(org.Id, db => db.CvDocuments.AsNoTracking().SingleAsync(d => d.Id == attachment.DocumentId));
        var sanitized = Encoding.Latin1.GetString(_store.Get(Buckets.Clean, StoredFile.KeyFor(org.Id, document.SanitizedPdfSha256)));
        foreach (var marker in new[] { "/JavaScript", "/JS", "/OpenAction", "/EmbeddedFile", "/URI", "/Launch", "/AcroForm", "payload.bin" })
            Assert.DoesNotContain(marker, sanitized, StringComparison.Ordinal);
        Assert.Contains("Senior Accountant", document.TextContent, StringComparison.Ordinal);
    }

    // ---- type checks, limits, encryption -------------------------------------------------------------

    [Fact]
    public async Task An_executable_is_rejected_by_its_magic_bytes_before_scanning()
    {
        var org = await OrgAsync();
        byte[] exe = [.. "MZ"u8, .. new byte[200]];
        exe[100] = 0x42;
        var message = await ReceiveAsync(org, ("cv.pdf", exe)); // the name lies; the bytes decide
        await DrainAsync();

        var attachment = await SingleAsync(org, message);
        Assert.Equal(AttachmentStatus.Rejected, attachment.Status);
        Assert.Equal(RejectReasons.UnsupportedType, attachment.RejectReason);
        Assert.DoesNotContain(_scanner.Seen, b => b.AsSpan().SequenceEqual(exe));
        Assert.DoesNotContain(_extractor.Seen, b => b.AsSpan().SequenceEqual(exe));
    }

    [Fact]
    public async Task A_password_protected_pdf_needs_manual_review_but_an_owner_locked_pdf_is_read()
    {
        var org = await OrgAsync();
        var message = await ReceiveAsync(org, ("a.pdf", Fixture("cv-user-locked.pdf")), ("b.pdf", Fixture("cv-owner-locked.pdf")));
        await DrainAsync();

        var attachments = await AttachmentsAsync(org, message);
        Assert.Equal(AttachmentStatus.Rejected, attachments[0].Status);
        Assert.Equal(RejectReasons.Encrypted, attachments[0].RejectReason);
        Assert.Equal(AttachmentStatus.Resolved, attachments[1].Status); // opens without a password: an ordinary CV
        // ClamAV could not see inside the locked one: it must never count as scanned clean (review M3).
        var locked = await InOrgAsync(org.Id, db => db.StoredFiles.AsNoTracking().SingleAsync(f => f.Sha256 == attachments[0].FileSha256));
        Assert.Equal(AvStatus.Error, locked.AvStatus);
        Assert.Equal(RejectReasons.NotScannableSignature, locked.AvSignature);
        var open = await InOrgAsync(org.Id, db => db.StoredFiles.AsNoTracking().SingleAsync(f => f.Sha256 == attachments[1].FileSha256));
        Assert.Equal(AvStatus.Clean, open.AvStatus);
    }

    [Fact]
    public async Task Files_over_25_mb_are_refused_whether_declared_or_not()
    {
        var org = await OrgAsync();
        var big = new byte[(int)StoredFile.MaxBytes + 1];
        "%PDF-1.7\n"u8.CopyTo(big);
        var providerId = "msg-" + Guid.NewGuid().ToString("N");
        // One declares its real size (never downloaded); one lies about it (cut off while streaming).
        _mailbox.Messages[providerId] =
        [
            (new RemoteAttachment("declared", "big.pdf", "application/pdf", big.LongLength, false, false), big),
            (new RemoteAttachment("lying", "small.pdf", "application/pdf", 1000, false, false), big),
        ];
        var message = await InOrgAsync(org.Id, async db =>
        {
            var m = new MailMessage { Id = Guid.CreateVersion7(), SourceId = org.SourceId, ProviderMessageId = providerId, ReceivedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow };
            db.MailMessages.Add(m);
            await db.SaveChangesAsync();
            return m.Id;
        });
        await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org.Id);
            await sp.GetRequiredService<PipelineScheduler>().EnqueueAsync(PipelineKinds.MessageAttachments, message, PipelinePriority.Live, default);
            return 0;
        });
        await DrainAsync();

        var attachments = await AttachmentsAsync(org, message);
        Assert.All(attachments, a => Assert.Equal(RejectReasons.TooLarge, a.RejectReason));
        Assert.Equal(0, _mailbox.Opened("declared"));
        Assert.Null(attachments.Single(a => a.ProviderAttachmentId == "lying").FileSha256);
    }

    // ---- idempotency and dedup -----------------------------------------------------------------------

    [Fact]
    public async Task The_same_file_in_two_messages_is_extracted_once_and_relisting_adds_nothing()
    {
        var org = await OrgAsync();
        var docx = Fixture("cv.docx");
        var first = await ReceiveAsync(org, ("cv.docx", docx));
        var second = await ReceiveAsync(org, ("my cv.docx", docx));
        await DrainAsync();

        var a1 = await SingleAsync(org, first);
        var a2 = await SingleAsync(org, second);
        Assert.Equal(AttachmentStatus.Resolved, a1.Status);
        Assert.Equal(AttachmentStatus.Resolved, a2.Status);
        Assert.Equal(a1.DocumentId, a2.DocumentId);
        Assert.Equal(1, _extractor.Seen.Count(b => b.AsSpan().SequenceEqual(docx)));
        Assert.Equal(1, _scanner.Seen.Count(b => b.AsSpan().SequenceEqual(docx)));
        var document = await InOrgAsync(org.Id, db => db.CvDocuments.AsNoTracking().SingleAsync(d => d.Id == a1.DocumentId));
        Assert.Equal("docx", document.Kind);
        var file = await InOrgAsync(org.Id, db => db.StoredFiles.AsNoTracking().SingleAsync(f => f.Sha256 == a1.FileSha256));
        Assert.Equal("docx", file.OriginalExt); // from what is inside, not from the sender's name
        // Phase 5: one person, one application to the same (no) job, delivered twice.
        var candidate = Assert.Single(await InOrgAsync(org.Id, db => db.Candidates.AsNoTracking().ToListAsync()));
        Assert.Equal(2, candidate.TimesReceived);
        Assert.Single(await InOrgAsync(org.Id, db => db.Applications.AsNoTracking().ToListAsync()));

        // Listing the message again (a re-run) adds no rows and queues nothing new.
        await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org.Id);
            await sp.GetRequiredService<PipelineScheduler>().EnqueueAsync(PipelineKinds.MessageAttachments, first, PipelinePriority.Live, default);
            return 0;
        });
        await DrainAsync();
        Assert.Single(await AttachmentsAsync(org, first));
        Assert.Equal(1, _extractor.Seen.Count(b => b.AsSpan().SequenceEqual(docx)));
    }

    [Fact]
    public async Task Enqueueing_twice_keeps_one_live_job()
    {
        var org = await OrgAsync();
        var entity = Guid.CreateVersion7();
        await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org.Id);
            var scheduler = sp.GetRequiredService<PipelineScheduler>();
            await scheduler.EnqueueAsync(PipelineKinds.AttachmentScan, entity, PipelinePriority.Live, default, TimeSpan.FromHours(1));
            await scheduler.EnqueueAsync(PipelineKinds.AttachmentScan, entity, PipelinePriority.Live, default, TimeSpan.FromHours(1));
            return 0;
        });
        Assert.Equal(1, await InOrgAsync(org.Id, db => db.PipelineJobs.CountAsync(j => j.EntityId == entity)));
    }

    // ---- failure handling ----------------------------------------------------------------------------

    [Fact]
    public async Task When_clamd_is_down_the_file_waits_in_quarantine_then_fails_after_six_attempts()
    {
        var org = await OrgAsync();
        var pdf = Fixture("cv-text.pdf");
        _scanner.Down = true;
        try
        {
            var message = await ReceiveAsync(org, ("cv.pdf", pdf));
            await DrainAsync();
            var attachment = await SingleAsync(org, message);
            Assert.Equal(AttachmentStatus.Downloaded, attachment.Status); // fails closed: never moves on unscanned
            var job = await InOrgAsync(org.Id, db => db.PipelineJobs.AsNoTracking().SingleAsync(j => j.EntityId == attachment.Id && j.Kind == PipelineKinds.AttachmentScan));
            Assert.Equal(PipelineJobStatus.Pending, job.Status);
            Assert.Equal(1, job.Attempts);
            Assert.True(job.RunAfter > DateTimeOffset.UtcNow); // backoff

            for (var i = 2; i <= PipelineJob.MaxAttempts; i++)
            {
                await InOrgAsync(org.Id, db => db.PipelineJobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(u => u.SetProperty(j => j.RunAfter, DateTimeOffset.UtcNow.AddSeconds(-1))));
                await DrainAsync();
            }
            job = await InOrgAsync(org.Id, db => db.PipelineJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id));
            Assert.Equal(PipelineJobStatus.Failed, job.Status);
            Assert.Equal("clamd unreachable.", job.LastError);
            attachment = await SingleAsync(org, message);
            Assert.Equal(AttachmentStatus.Failed, attachment.Status);
            Assert.DoesNotContain(_extractor.Seen, b => b.AsSpan().SequenceEqual(pdf));

            // Admin → Pipeline shows the failure; a retry (once clamd is back) finishes the file.
            _scanner.Down = false;
            var admin = await _api.CreateUserAsync(org.Id, Roles.Admin);
            var failed = await admin.Client.GetJsonAsync("/api/admin/pipeline/jobs/failed");
            Assert.Contains(failed.EnumerateArray(), j => j.GetProperty("id").GetGuid() == job.Id);
            var summary = await admin.Client.GetJsonAsync("/api/admin/pipeline/summary");
            Assert.True(summary.GetProperty("failedLastHour").GetInt32() >= 1);

            var retried = await admin.Client.PostJsonAsync($"/api/admin/pipeline/jobs/{job.Id}/retry");
            Assert.Equal(1, retried.GetProperty("requeued").GetInt32());
            Assert.Equal(AttachmentStatus.Downloaded, (await SingleAsync(org, message)).Status);
            await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/pipeline/jobs/{job.Id}/retry"), System.Net.HttpStatusCode.Conflict);
            await DrainAsync();
            Assert.Equal(AttachmentStatus.Resolved, (await SingleAsync(org, message)).Status);
            Assert.True(await InOrgAsync(org.Id, db => db.AuditLog.AnyAsync(a => a.Action == AuditActions.PipelineRetried && a.EntityId == job.Id.ToString())));
        }
        finally
        {
            _scanner.Down = false;
        }
    }

    [Fact]
    public async Task Admins_see_and_acknowledge_infected_file_alerts_and_other_roles_cannot()
    {
        var org = await OrgAsync();
        var message = await ReceiveAsync(org, ("cv.txt", Eicar()));
        await DrainAsync();
        var attachment = await SingleAsync(org, message);

        var admin = await _api.CreateUserAsync(org.Id, Roles.Admin);
        var summary = await admin.Client.GetJsonAsync("/api/admin/pipeline/summary");
        Assert.Equal(1, summary.GetProperty("infectedUnacknowledged").GetInt32());
        Assert.Equal(1, summary.GetProperty("attachments").GetProperty("Infected").GetInt32());
        var alerts = await admin.Client.GetJsonAsync("/api/admin/pipeline/attachments?unacknowledged=true");
        var alert = Assert.Single(alerts.EnumerateArray());
        Assert.Equal(attachment.Id, alert.GetProperty("id").GetGuid());
        Assert.Equal("cv.txt", alert.GetProperty("fileName").GetString());

        var acknowledged = await admin.Client.PostJsonAsync($"/api/admin/pipeline/attachments/{attachment.Id}/acknowledge");
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, acknowledged.GetProperty("alertAcknowledgedAt").ValueKind);
        summary = await admin.Client.GetJsonAsync("/api/admin/pipeline/summary");
        Assert.Equal(0, summary.GetProperty("infectedUnacknowledged").GetInt32());
        Assert.True(await InOrgAsync(org.Id, db => db.AuditLog.AnyAsync(a => a.Action == AuditActions.FileInfectedAcknowledged)));

        var recruiter = await _api.CreateUserAsync(org.Id, Roles.Recruiter);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/pipeline/summary")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync($"/api/admin/pipeline/attachments/{attachment.Id}/acknowledge")).StatusCode);

        // Another org's admin sees none of it.
        var otherOrg = await _api.CreateOrgAsync();
        var otherAdmin = await _api.CreateUserAsync(otherOrg, Roles.Admin);
        Assert.Empty((await otherAdmin.Client.GetJsonAsync("/api/admin/pipeline/attachments")).EnumerateArray());
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await otherAdmin.Client.PostAsync($"/api/admin/pipeline/attachments/{attachment.Id}/acknowledge")).StatusCode);
    }

    // ---- sandbox network -----------------------------------------------------------------------------

    private const string EgressProbe = """
        import socket
        results = []
        try:
            socket.getaddrinfo("example.com", 443)
            results.append("dns:resolved")
        except OSError:
            results.append("dns:blocked")
        for host, port in (("1.1.1.1", 443), ("8.8.8.8", 53), ("9.9.9.9", 443)):
            try:
                socket.create_connection((host, port), timeout=3).close()
                results.append(f"tcp:{host}:open")
            except OSError:
                results.append(f"tcp:{host}:blocked")
        print(" ".join(results))
        """;

    [Fact]
    public async Task The_extractor_container_has_no_internet()
    {
        // The real image, hardened as in compose, on an internal network like sandbox-extract.
        await using var network = SandboxFixture.InternalNetwork();
        await network.CreateAsync();
        await using var extractor = SandboxFixture.Hardened(new ContainerBuilder(SandboxFixture.ExtractorImage))
            .WithNetwork(network)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("python", "-c",
                "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8000/health', timeout=4)"))
            .Build();
        await extractor.StartAsync();

        var probe = await extractor.ExecAsync(["python", "-c", EgressProbe]);
        Assert.Equal(0, probe.ExitCode);
        Assert.Equal("dns:blocked tcp:1.1.1.1:blocked tcp:8.8.8.8:blocked tcp:9.9.9.9:blocked", probe.Stdout.Trim());
        var user = await extractor.ExecAsync(["id", "-u"]);
        Assert.Equal("10002", user.Stdout.Trim()); // non-root
        var write = await extractor.ExecAsync(["sh", "-c", "touch /app/x 2>/dev/null && echo writable || echo read-only"]);
        Assert.Equal("read-only", write.Stdout.Trim());
    }

    [Fact]
    public void Compose_keeps_the_extractor_on_an_internal_network_of_its_own()
    {
        var compose = File.ReadAllText(Path.Combine(PostgresFixture.RepoRoot(), "deploy", "docker-compose.yml"));
        Assert.Matches(new Regex(@"^  sandbox-extract: \{ internal: true \}", RegexOptions.Multiline), compose);
        Assert.Matches(new Regex(@"^  sandbox-av: \{ internal: true \}", RegexOptions.Multiline), compose);
        var services = Regex.Matches(compose, @"^  ([a-z-]+):\n(?:(?!^  \S).*\n)*?    networks: \[([^\]]*)\]", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries));
        Assert.Equal(["sandbox-extract"], services["extractor"]);
        Assert.Equal(["sandbox-av"], services["clamd"]);
        // Only the worker shares a network with either sandbox process.
        Assert.Equal(["worker"], services.Where(s => s.Key != "extractor" && s.Value.Contains("sandbox-extract")).Select(s => s.Key));
        Assert.Equal(["worker"], services.Where(s => s.Key != "clamd" && s.Value.Contains("sandbox-av")).Select(s => s.Key));
    }

    public void Dispose() => _api.Dispose();

    // ---- fakes ---------------------------------------------------------------------------------------

    private sealed class FakeMailbox : IMailSource
    {
        public ConcurrentDictionary<string, List<(RemoteAttachment Meta, byte[] Bytes)>> Messages { get; } = new();
        private readonly ConcurrentDictionary<string, int> _opened = new();

        public int Opened(string attachmentId) => _opened.GetValueOrDefault(attachmentId);

        public MailSourceKind Kind => MailSourceKind.Graph;

        public Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RemoteAttachment>>(Messages.TryGetValue(messageId, out var list) ? list.Select(a => a.Meta).ToList() : []);

        public Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct)
        {
            _opened.AddOrUpdate(attachmentId, 1, (_, n) => n + 1);
            var bytes = Messages[messageId].Single(a => a.Meta.Id == attachmentId).Bytes;
            return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
        }

        public Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct) => Task.FromResult(new ConnectionTestResult(true, "ok"));
    }

    private sealed class MemoryStore : IObjectStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _objects = new();

        public bool Has(string bucket, string key) => _objects.ContainsKey($"{bucket}/{key}");
        public byte[] Get(string bucket, string key) => _objects[$"{bucket}/{key}"];
        public IEnumerable<string> Keys(string bucket) => _objects.Keys.Where(k => k.StartsWith(bucket + "/", StringComparison.Ordinal));

        public async Task PutAsync(string bucket, string key, Stream content, string contentType, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            _objects[$"{bucket}/{key}"] = ms.ToArray();
        }

        public Task<bool> ExistsAsync(string bucket, string key, CancellationToken ct) => Task.FromResult(Has(bucket, key));

        public Task<byte[]> ReadAllAsync(string bucket, string key, long maxBytes, CancellationToken ct)
        {
            var bytes = Get(bucket, key);
            return bytes.LongLength > maxBytes ? throw new InvalidOperationException("Too large.") : Task.FromResult(bytes);
        }

        public Task<StoredObject?> OpenAsync(string bucket, string key, CancellationToken ct) =>
            Task.FromResult(_objects.TryGetValue($"{bucket}/{key}", out var b) ? new StoredObject(new MemoryStream(b), "application/octet-stream", b.Length) : null);
    }

    private sealed class RecordingScanner(IVirusScanner inner) : IVirusScanner
    {
        public ConcurrentQueue<byte[]> Seen { get; } = new();
        public bool Down { get; set; }

        public Task<ScanVerdict> ScanAsync(byte[] content, CancellationToken ct)
        {
            if (Down) throw new VirusScanException("clamd unreachable.");
            Seen.Enqueue(content);
            return inner.ScanAsync(content, ct);
        }
    }

    private sealed class RecordingExtractor(IDocumentExtractor inner) : IDocumentExtractor
    {
        public ConcurrentQueue<byte[]> Seen { get; } = new();

        public Task<DocumentExtraction> ExtractAsync(byte[] content, int maxPages, CancellationToken ct)
        {
            Seen.Enqueue(content);
            return inner.ExtractAsync(content, maxPages, ct);
        }
    }
}
