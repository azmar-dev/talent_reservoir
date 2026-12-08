using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 5: dedup and candidate resolution through the real pipeline stages and Postgres. ClamAV and the extractor are
/// replaced by fakes here (Phase 4's tests cover them): the fake extractor returns the text after a "%PDF-1.7" line, so
/// each test controls the CV text exactly. All CV text is synthetic (rule 8).
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed partial class CandidateTests : IDisposable
{
    private readonly TestApi _api;
    private readonly FakeMailbox _mailbox = new();
    private readonly FakeLlm _llm = new();
    private readonly FakeExtractor _extractor = new();
    private readonly Router _router;

    public CandidateTests(PostgresFixture pg)
    {
        _router = new Router(_llm);
        _api = new TestApi(pg, services: s =>
        {
            s.AddThreatPipeline(PipelineSettings.Default);
            s.RemoveAll<IMailSource>();
            s.AddSingleton<IMailSource>(_mailbox);
            s.RemoveAll<IObjectStore>();
            s.AddSingleton<IObjectStore>(new MemoryObjectStore());
            s.RemoveAll<IVirusScanner>();
            s.AddSingleton<IVirusScanner>(new CleanScanner());
            s.RemoveAll<IDocumentExtractor>();
            s.AddSingleton<IDocumentExtractor>(_extractor);
            s.RemoveAll<ILlmProviderRouter>();
            s.AddSingleton<ILlmProviderRouter>(_router);
        });
    }

    // ---- synthetic CVs -----------------------------------------------------------------------------------

    private static readonly string[] Words =
    [
        "managed", "accounts", "payable", "ledger", "reconciliation", "budget", "forecast", "audit", "team", "reports", "monthly", "close",
        "invoices", "vendors", "payroll", "tax", "compliance", "erp", "excel", "analysis", "variance", "cash", "flow", "statements",
        "quarterly", "review", "process", "improved", "reduced", "errors", "trained", "staff", "policies", "controls", "internal",
    ];

    /// <summary>~700 words of CV-like text: long enough for SimHash to tell a one-word edit from a different CV.</summary>
    private static string CvText(int seed, string header = "")
    {
        var random = new Random(seed);
        var sb = new StringBuilder(header);
        sb.Append("Profile\n");
        for (var i = 0; i < 700; i++) sb.Append(Words[random.Next(Words.Length)]).Append(i % 12 == 11 ? '\n' : ' ');
        return sb.ToString();
    }

    private static byte[] Pdf(string text, string variant = "") => Encoding.UTF8.GetBytes($"%PDF-1.7\n{variant}\n%%TEXT\n{text}");

    // ---- helpers -----------------------------------------------------------------------------------------

    private sealed record Org(Guid Id, Guid SourceA, Guid SourceB);

    private static readonly string[] Mailboxes = ["cv@example.test", "jobs@example.test"];

    private async Task<Org> OrgAsync(string? phoneRegion = null)
    {
        var orgId = await _api.CreateOrgAsync();
        return await InOrgAsync(orgId, async (db, sp) =>
        {
            var org = await db.Organizations.SingleAsync(o => o.Id == orgId);
            var settings = OrgSettings.FromJson(org.SettingsJson);
            org.SettingsJson = (settings with { DefaultPhoneRegion = phoneRegion }).ToJson();
            var ids = new List<Guid>();
            foreach (var address in Mailboxes)
            {
                var source = new MailSource
                {
                    Id = Guid.CreateVersion7(), OrgId = orgId, Name = address, Kind = MailSourceKind.Graph, Address = address,
                    Mode = MailSourceMode.Live, Enabled = true, TestStatus = MailSourceTestStatus.Succeeded, TenantId = "t", ClientId = "c",
                };
                source.ConfigEncrypted = sp.GetRequiredService<MailSourceSecrets>().Protect(orgId, source.Id, new MailSecret { ClientSecret = "s" });
                db.MailSources.Add(source);
                ids.Add(source.Id);
            }
            await db.SaveChangesAsync();
            return new Org(orgId, ids[0], ids[1]);
        });
    }

    private Task<Guid> JobAsync(Org org, int seq) => InOrgAsync(org.Id, async (db, _) =>
    {
        var job = new Job { Id = Guid.CreateVersion7(), Code = $"JOB-2026-{seq:D4}-X", CodePrefix = "JOB", CodeYear = 2026, CodeSeq = seq, Title = $"Role {seq}" };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    });

    private async Task<Guid> ReceiveAsync(Org org, byte[] file, Guid? jobId = null, Guid? source = null, DateTimeOffset? at = null, string? from = null, params byte[][] more)
    {
        var providerId = "msg-" + Guid.NewGuid().ToString("N");
        var files = new[] { file }.Concat(more).ToList();
        _mailbox.Messages[providerId] = files.Select((f, i) =>
            (new RemoteAttachment($"att-{i}", $"cv{i}.pdf", "application/pdf", f.LongLength, false, false), f)).ToList();
        return await InOrgAsync(org.Id, async (db, sp) =>
        {
            var message = new MailMessage
            {
                Id = Guid.CreateVersion7(), SourceId = source ?? org.SourceA, ProviderMessageId = providerId, ReceivedAt = at ?? DateTimeOffset.UtcNow,
                Subject = "Application", AttachmentCount = files.Count, CreatedAt = DateTimeOffset.UtcNow, FromAddress = from,
                JobId = jobId, JobMatch = jobId is null ? JobMatch.None : JobMatch.Exact,
            };
            db.MailMessages.Add(message);
            await db.SaveChangesAsync();
            await sp.GetRequiredService<PipelineScheduler>().EnqueueAsync(PipelineKinds.MessageAttachments, message.Id, PipelinePriority.Live, default);
            return message.Id;
        });
    }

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

    private Task<T> InOrgAsync<T>(Guid org, Func<AppDbContext, IServiceProvider, Task<T>> query) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return query(sp.GetRequiredService<AppDbContext>(), sp);
    });

    private Task<List<Candidate>> CandidatesAsync(Org org) =>
        InOrgAsync(org.Id, (db, _) => db.Candidates.AsNoTracking().Where(c => c.MergedIntoId == null).OrderBy(c => c.CodeSeq).ToListAsync());

    private Task<Guid?> CandidateOfAsync(Org org, Guid message) => InOrgAsync(org.Id, (db, _) =>
        db.Attachments.AsNoTracking().Where(a => a.MessageId == message)
            .Join(db.CvDocuments.AsNoTracking(), a => a.DocumentId, d => d.Id, (a, d) => d.CandidateId).FirstAsync());

    // ---- acceptance ----------------------------------------------------------------------------------------

    [Fact]
    public async Task The_same_file_three_times_to_two_jobs_from_two_mailboxes_is_one_candidate_with_two_applications()
    {
        var org = await OrgAsync();
        var (job1, job2) = (await JobAsync(org, 1), await JobAsync(org, 2));
        var file = Pdf(CvText(1, "Sam Sample\nsam.sample@example.test\n"));

        await ReceiveAsync(org, file, job1, org.SourceA);
        await DrainAsync();
        var llmCallsAfterFirst = _llm.Requests.Count(r => r.Purpose == LlmPurpose.Extraction);
        await ReceiveAsync(org, file, job1, org.SourceB);
        await ReceiveAsync(org, file, job2, org.SourceB);
        await DrainAsync();

        var candidate = Assert.Single(await CandidatesAsync(org));
        Assert.Equal(1, await InOrgAsync(org.Id, (db, _) => db.CvDocuments.CountAsync()));
        var applications = await InOrgAsync(org.Id, (db, _) => db.Applications.AsNoTracking().OrderBy(a => a.CreatedAt).ToListAsync());
        Assert.Equal(2, applications.Count);
        Assert.Equal(new[] { job1, job2 }.Order(), applications.Select(a => a.JobId!.Value).Order());
        Assert.All(applications, a => Assert.Equal(Attribution.Exact, a.Attribution));
        Assert.Equal(3, candidate.TimesReceived);
        Assert.Equal(new[] { job1, job2 }.Order().ToArray(), candidate.JobIds.Order().ToArray());
        var job1App = applications.Single(a => a.JobId == job1).Id;
        Assert.Equal(2, await InOrgAsync(org.Id, (db, _) => db.ApplicationMessages.CountAsync(m => m.ApplicationId == job1App)));

        // One LLM call for the one new document, zero extra for the copies; one extraction only.
        Assert.Equal(1, llmCallsAfterFirst);
        Assert.Single(_llm.Requests, r => r.Purpose == LlmPurpose.Extraction);
        Assert.Equal(1, _extractor.Calls);
        Assert.True(await InOrgAsync(org.Id, (db, _) => db.SearchOutbox.AnyAsync(o => o.EntityId == candidate.Id && o.Op == SearchOp.Upsert)));
    }

    [Fact]
    public async Task A_companys_careers_address_quoted_in_two_cvs_does_not_make_them_one_candidate()
    {
        var org = await OrgAsync();
        await InOrgAsync(org.Id, async (db, _) =>
        {
            db.Companies.Add(new Company
            {
                Id = Guid.CreateVersion7(), Name = "Example Trading", JobCodePrefix = "EXT",
                SettingsJson = new CompanySettings { CareersEmail = "careers@trading.example" }.ToJson(),
            });
            return await db.SaveChangesAsync();
        });
        await ReceiveAsync(org, Pdf(CvText(31, "Ari Example\nTo: careers@trading.example\n")));
        await ReceiveAsync(org, Pdf(CvText(32, "Noor Sample\nTo: careers@trading.example\n")));
        await DrainAsync();
        Assert.Equal(2, (await CandidatesAsync(org)).Count); // ADR 0026: the company's address is the org's own
    }

    [Fact]
    public async Task A_near_identical_cv_is_a_new_version_on_the_same_candidate_and_becomes_primary()
    {
        var org = await OrgAsync();
        var original = CvText(2);
        var words = original.Split(' ');
        words[300] = "kubernetes";
        var edited = string.Join(' ', words);
        Assert.InRange(SimHash.Distance(SimHash.Compute(Normalize(original)), SimHash.Compute(Normalize(edited))), 0, 3); // precondition

        var first = await ReceiveAsync(org, Pdf(original), at: DateTimeOffset.UtcNow.AddDays(-30));
        await DrainAsync();
        var second = await ReceiveAsync(org, Pdf(edited));
        await DrainAsync();

        var candidate = Assert.Single(await CandidatesAsync(org));
        Assert.Equal(candidate.Id, await CandidateOfAsync(org, first));
        Assert.Equal(candidate.Id, await CandidateOfAsync(org, second));
        var documents = await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().OrderBy(d => d.CreatedAt).ToListAsync());
        Assert.Equal(2, documents.Count);
        Assert.Equal(documents[1].Id, candidate.PrimaryDocumentId); // the newer version
        Assert.Equal(2, _llm.Requests.Count(r => r.Purpose == LlmPurpose.Extraction)); // changed content: extracted again
        Assert.Equal(2, candidate.TimesReceived);
    }

    [Fact]
    public async Task The_same_text_in_another_file_is_linked_to_the_same_document_without_an_llm_call()
    {
        var org = await OrgAsync();
        var text = CvText(3);
        await ReceiveAsync(org, Pdf(text, "exported by tool A"));
        await DrainAsync();
        await ReceiveAsync(org, Pdf(text, "exported by tool B"));
        await DrainAsync();

        Assert.Single(await CandidatesAsync(org));
        var document = Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().ToListAsync()));
        Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CvDocumentFiles.AsNoTracking().Where(f => f.DocumentId == document.Id).ToListAsync()));
        Assert.Equal(2, _extractor.Calls);
        Assert.Single(_llm.Requests, r => r.Purpose == LlmPurpose.Extraction);
        Assert.Single(_llm.Requests, r => r.Purpose == LlmPurpose.Classification); // the type belongs to the document, checked once
        // A third copy of the second file is an exact-file match through cv_document_files: no extraction at all.
        await ReceiveAsync(org, Pdf(text, "exported by tool B"));
        await DrainAsync();
        Assert.Equal(2, _extractor.Calls);
        Assert.Equal(3, Assert.Single(await CandidatesAsync(org)).TimesReceived);
    }

    // ---- identity --------------------------------------------------------------------------------------

    [Fact]
    public async Task Different_cvs_with_the_same_email_or_phone_are_the_same_person()
    {
        var org = await OrgAsync(phoneRegion: "GB");
        var a = await ReceiveAsync(org, Pdf(CvText(10, "Robin Example\nRobin.Example+jobs@gmail.com\n")));
        var b = await ReceiveAsync(org, Pdf(CvText(11, "R. Example\nrobin.example@googlemail.com\nTel: +44 20 7946 0958\n")));
        var c = await ReceiveAsync(org, Pdf(CvText(12, "Robin E.\nPhone: 020 7946 0958\n")));
        await DrainAsync();

        var candidate = Assert.Single(await CandidatesAsync(org));
        foreach (var m in new[] { a, b, c }) Assert.Equal(candidate.Id, await CandidateOfAsync(org, m));
        Assert.Equal("robin.example@gmail.com", candidate.PrimaryEmail);
        Assert.Equal("+442079460958", candidate.PrimaryPhoneE164);
        Assert.Equal(3, await InOrgAsync(org.Id, (db, _) => db.CvDocuments.CountAsync(d => d.CandidateId == candidate.Id)));
    }

    [Fact]
    public async Task A_referee_listed_at_the_end_of_a_cv_does_not_join_two_people()
    {
        var org = await OrgAsync();
        await ReceiveAsync(org, Pdf(CvText(20, "Kim Referee\nkim.referee@example.test\n")));
        await ReceiveAsync(org, Pdf(CvText(21, "Lee Applicant\nlee.applicant@example.test\n") + "\nReferences\nKim Referee kim.referee@example.test\n"));
        await DrainAsync();
        Assert.Equal(2, (await CandidatesAsync(org)).Count);
    }

    [Fact]
    public async Task Email_matching_one_candidate_and_phone_another_is_flagged_never_merged()
    {
        var org = await OrgAsync(phoneRegion: "GB");
        var a = await ReceiveAsync(org, Pdf(CvText(30, "Alex One\nalex.one@example.test\n")));
        var b = await ReceiveAsync(org, Pdf(CvText(31, "Blair Two\n+44 161 496 0123\n")));
        await DrainAsync();
        var mixed = await ReceiveAsync(org, Pdf(CvText(32, "Alex One\nalex.one@example.test\n+44 161 496 0123\n")));
        await DrainAsync();

        var candidates = await CandidatesAsync(org);
        Assert.Equal(2, candidates.Count);
        var (one, two) = (await CandidateOfAsync(org, a), await CandidateOfAsync(org, b));
        Assert.Equal(one, await CandidateOfAsync(org, mixed)); // the email is the stronger identifier
        var conflict = Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CandidateConflicts.AsNoTracking().ToListAsync()));
        Assert.Equal((one!.Value, two!.Value, "EmailVsPhone", ConflictStatus.Open), (conflict.CandidateAId, conflict.CandidateBId, conflict.Reason, conflict.Status));

        // Re-running resolution adds nothing (rule 10).
        await InOrgAsync(org.Id, async (db, sp) =>
        {
            foreach (var att in await db.Attachments.Where(x => x.MessageId == mixed).ToListAsync())
            {
                att.Status = AttachmentStatus.Extracted;
                await db.SaveChangesAsync();
                await sp.GetRequiredService<PipelineScheduler>().EnqueueAsync(PipelineKinds.AttachmentResolve, att.Id, PipelinePriority.Live, default);
            }
            return 0;
        });
        await DrainAsync();
        Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CandidateConflicts.AsNoTracking().ToListAsync()));
        Assert.Equal(1, await InOrgAsync(org.Id, (db, _) => db.ApplicationMessages.CountAsync(m => m.MessageId == mixed)));
    }

    [Fact]
    public async Task Short_texts_are_never_matched_by_text_and_images_without_text_make_no_candidate()
    {
        var org = await OrgAsync();
        await ReceiveAsync(org, Pdf("scan one"));
        await ReceiveAsync(org, Pdf("scan one", "another file"));
        await DrainAsync();
        Assert.Empty(await CandidatesAsync(org)); // nothing readable: not taken for a CV (ADR 0027)
        Assert.Equal(2, await InOrgAsync(org.Id, (db, _) => db.CvDocuments.CountAsync())); // and not matched to each other by text
        Assert.Equal(0, _llm.Requests.Count(r => r.Purpose == LlmPurpose.Classification)); // no text to check
    }

    // ---- document types (ADR 0027) ---------------------------------------------------------------------

    private const string Certificate = "CERTIFICATE OF ATTENDANCE\nThis is to certify that the bearer has successfully completed the training course on site safety. ";
    private const string Recommendation = "To whom it may concern\nThis letter of recommendation confirms our former accountant. Contact the referee: referee@example.test +964 750 111 2233\n";
    private const string Quotation = "QUOTATION\nQuote No: 1042\nItem Qty Unit Price Total\nPumps 4 1200 4800\nGrand total 4800\nPayment terms: 30 days\nBank details: IBAN\n";

    /// <summary>The fake AI agrees with the words in the text, as a real check would.</summary>
    private static string TypeOf(LlmJsonRequest r) =>
        r.Input.Contains("QUOTATION", StringComparison.Ordinal) || r.Input.Contains("COMPANY PROFILE", StringComparison.Ordinal) ? "business"
        : r.Input.Contains("CERTIFICATE", StringComparison.Ordinal) || r.Input.Contains("To whom it may concern", StringComparison.Ordinal) ? "supporting" : "cv";

    [Fact]
    public async Task A_cv_with_its_certificates_and_letters_is_one_person_with_other_documents()
    {
        var org = await OrgAsync();
        _llm.Type = TypeOf;
        var message = await ReceiveAsync(org, Pdf(CvText(40, "Jo Sender\njo.sender@example.test\nWork experience\nEducation\nSkills\n")),
            more: [Pdf(Certificate + CvText(41)), Pdf(Recommendation + CvText(42)), Pdf(Certificate + CvText(43))]);
        await DrainAsync();
        var candidate = Assert.Single(await CandidatesAsync(org));
        Assert.Equal(1, candidate.TimesReceived);
        var documents = await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().Where(d => d.CandidateId == candidate.Id).ToListAsync());
        Assert.Equal(4, documents.Count);
        var cv = Assert.Single(documents, d => d.DocType == DocumentType.Cv);
        Assert.Equal(cv.Id, candidate.PrimaryDocumentId);
        Assert.Equal(3, documents.Count(d => d.DocType == DocumentType.Supporting));
        Assert.All(documents.Where(d => d.DocType != DocumentType.Cv), d => Assert.Equal(ExtractionStatus.Skipped, d.ExtractionStatus)); // no full AI reading
        // Only the CV makes an application; the referee's contacts in the letter are nobody's identity.
        Assert.Equal(1, await InOrgAsync(org.Id, (db, _) => db.Applications.CountAsync(a => a.MessageId == message)));
        var identifiers = await InOrgAsync(org.Id, (db, _) => db.CandidateIdentifiers.AsNoTracking().Select(i => i.ValueNormalized).ToListAsync());
        Assert.DoesNotContain("referee@example.test", identifiers);
        Assert.Equal(4, _llm.Requests.Count(r => r.SchemaName == "doc_type.v1")); // one quick check per document
        Assert.Equal(1, _llm.Requests.Count(r => r.SchemaName == "cv_extraction.v1"));

        // The candidate page lists them; the CV tab shows the CV, the others go to Other documents.
        var detail = await InOrgAsync(org.Id, (_, sp) => sp.GetRequiredService<Infrastructure.Candidates.CandidateWorkspace>().GetAsync(candidate.Id, null, default));
        Assert.Equal(3, detail!.Documents.Count(d => d.DocType == "Supporting"));
    }

    [Fact]
    public async Task An_email_with_no_cv_makes_no_candidate()
    {
        var org = await OrgAsync();
        _llm.Type = TypeOf;
        var message = await ReceiveAsync(org, Pdf(Quotation + CvText(44)), more: [Pdf("COMPANY PROFILE\nOur services\nOur clients\n" + CvText(45))]);
        await DrainAsync();
        Assert.Empty(await CandidatesAsync(org));
        var attachments = await InOrgAsync(org.Id, (db, _) => db.Attachments.AsNoTracking().Where(a => a.MessageId == message).ToListAsync());
        Assert.All(attachments, a => Assert.Equal((AttachmentStatus.Ignored, RejectReasons.NotCv), (a.Status, a.RejectReason)));
        Assert.Equal(0, _llm.Requests.Count(r => r.SchemaName == "cv_extraction.v1"));
    }

    [Fact]
    public async Task The_ai_check_overrules_the_local_rules()
    {
        var org = await OrgAsync();
        _llm.Type = _ => "business"; // the rules see a long text with no signal and guess CV
        await ReceiveAsync(org, Pdf(CvText(46)));
        await DrainAsync();
        Assert.Empty(await CandidatesAsync(org));
        var doc = Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().ToListAsync()));
        Assert.Equal((DocumentType.Business, "ai:fake-model"), (doc.DocType, doc.DocTypeBy));
        var check = Assert.Single(_llm.Requests, r => r.Purpose == LlmPurpose.Classification);
        Assert.Contains("<email_subject>", check.Input, StringComparison.Ordinal); // the subject is a hint to the check too
    }

    [Fact]
    public async Task Without_an_ai_provider_the_local_rules_decide()
    {
        var org = await OrgAsync();
        _router.Off = true;
        await ReceiveAsync(org, Pdf(CvText(47, "Work experience\nEducation\nSkills\nLanguages\n")), more: [Pdf(Quotation + CvText(48))]);
        await DrainAsync();
        var candidate = Assert.Single(await CandidatesAsync(org));
        var docs = await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().ToListAsync());
        Assert.Equal([(DocumentType.Business, "rules"), (DocumentType.Cv, "rules")], docs.Select(d => (d.DocType, d.DocTypeBy!)).OrderBy(x => x.DocType.ToString()).ToList());
        Assert.All(docs, d => Assert.Equal(candidate.Id, d.CandidateId)); // the quotation came with a CV: it is one of the person's other documents
    }

    [Fact]
    public async Task A_provider_that_may_train_is_never_asked_the_type()
    {
        var org = await OrgAsync();
        _llm.DataPolicy = LlmDataPolicy.TrainingAllowed;
        _llm.Type = TypeOf;
        await ReceiveAsync(org, Pdf(Recommendation + "Mr Karwan Omer worked with us. " + CvText(53)));
        await DrainAsync();
        Assert.Equal(0, _llm.Requests.Count(r => r.Purpose == LlmPurpose.Classification)); // letters are full of names (review M1)
        var doc = Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().ToListAsync()));
        Assert.Equal((DocumentType.Supporting, "rules"), (doc.DocType, doc.DocTypeBy));
    }

    [Fact]
    public async Task An_admin_overrules_the_check_and_a_set_aside_file_becomes_a_candidate()
    {
        var org = await OrgAsync();
        _llm.Type = _ => "business"; // a wrong answer
        var message = await ReceiveAsync(org, Pdf(CvText(54, "Dana Four\ndana.four@example.test\n")));
        await DrainAsync();
        Assert.Empty(await CandidatesAsync(org));
        var attachment = Assert.Single(await InOrgAsync(org.Id, (db, _) => db.Attachments.AsNoTracking().Where(a => a.MessageId == message).ToListAsync()));

        var recruiter = await _api.CreateUserAsync(org.Id, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync($"/api/admin/pipeline/attachments/{attachment.Id}/treat-as-cv", new { })).StatusCode);
        var admin = await _api.CreateUserAsync(org.Id, Roles.Admin);
        var row = await admin.Client.PostJsonAsync($"/api/admin/pipeline/attachments/{attachment.Id}/treat-as-cv", new { });
        Assert.Equal("Extracted", row.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync($"/api/admin/pipeline/attachments/{attachment.Id}/treat-as-cv", new { })).StatusCode);
        await DrainAsync();

        var candidate = Assert.Single(await CandidatesAsync(org));
        Assert.Equal("dana.four@example.test", candidate.PrimaryEmail);
        var doc = Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().ToListAsync()));
        Assert.Equal(DocumentType.Cv, doc.DocType);
        Assert.StartsWith("user:", doc.DocTypeBy, StringComparison.Ordinal);
        Assert.Equal(ExtractionStatus.Done, doc.ExtractionStatus);
        Assert.Equal(1, await InOrgAsync(org.Id, (db, _) => db.AuditLog.CountAsync(e => e.Action == AuditActions.DocumentTreatedAsCv)));
    }

    [Fact]
    public async Task Letters_with_a_disputed_cv_are_held_back_until_placed_again()
    {
        var org = await OrgAsync(phoneRegion: "GB");
        _llm.Type = TypeOf;
        await ReceiveAsync(org, Pdf(CvText(55, "Alex One\nalex.one@example.test\n")));
        await ReceiveAsync(org, Pdf(CvText(56, "Blair Two\n+44 161 496 0123\n")));
        await DrainAsync();
        // A CV with one person's email and another's phone, plus a letter: the letter is not slipped onto either.
        var mixed = await ReceiveAsync(org, Pdf(CvText(57, "Alex One\nalex.one@example.test\n+44 161 496 0123\n")), more: [Pdf(Recommendation + CvText(58))]);
        await DrainAsync();
        Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CandidateConflicts.AsNoTracking().ToListAsync()));
        var letter = await InOrgAsync(org.Id, (db, _) => db.Attachments.AsNoTracking()
            .Join(db.CvDocuments, a => a.DocumentId, d => d.Id, (a, d) => new { a, d }).Where(x => x.a.MessageId == mixed && x.d.DocType == DocumentType.Supporting)
            .Select(x => new { x.a.Id, x.a.Status, x.a.RejectReason, x.d.CandidateId }).SingleAsync());
        Assert.Equal((AttachmentStatus.Ignored, RejectReasons.CvDisputed, (Guid?)null), (letter.Status, letter.RejectReason, letter.CandidateId));

        // Settled by an Admin, then placed again.
        await InOrgAsync(org.Id, (db, _) => db.CandidateConflicts.ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, ConflictStatus.Dismissed)));
        var admin = await _api.CreateUserAsync(org.Id, Roles.Admin);
        await admin.Client.PostJsonAsync($"/api/admin/pipeline/attachments/{letter.Id}/place-again", new { });
        await DrainAsync();
        var placed = await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().Where(d => d.DocType == DocumentType.Supporting).Select(d => d.CandidateId).SingleAsync());
        Assert.Equal(await CandidateOfAsync(org, mixed), placed);
    }

    [Fact]
    public async Task With_several_cvs_a_certificate_joins_the_person_its_contacts_name()
    {
        var org = await OrgAsync();
        _llm.Type = TypeOf;
        await ReceiveAsync(org, Pdf(CvText(49, "Ann One\nann.one@example.test\n")),
            more: [Pdf(CvText(50, "Bo Two\nbo.two@example.test\n")), Pdf(Certificate + "Holder: bo.two@example.test\n" + CvText(51)), Pdf(Certificate + CvText(52))]);
        await DrainAsync();
        var people = await CandidatesAsync(org);
        Assert.Equal(2, people.Count);
        var bo = people.Single(p => p.PrimaryEmail == "bo.two@example.test");
        var docs = await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().Where(d => d.DocType == DocumentType.Supporting).ToListAsync());
        Assert.Equal(2, docs.Count);
        Assert.Single(docs, d => d.CandidateId == bo.Id);
        Assert.Single(docs, d => d.CandidateId == null); // contacts name nobody of the two: not guessed
    }

    // ---- LLM data policy -------------------------------------------------------------------------------

    [Fact]
    public async Task No_email_phone_or_link_ever_reaches_the_llm()
    {
        var org = await OrgAsync(phoneRegion: "GB");
        var header = "Casey Private\ncasey.private@example.test\nMobile: +44 7700 900123\nhome 020 7946 0000\n"
                     + "https://www.linkedin.com/in/casey-private-123 github.com/caseyp https://casey.example.test/portfolio\n"
                     + "Date of birth: 01/02/1990\nNational ID: 1234567890123\n";
        await ReceiveAsync(org, Pdf(CvText(50, header) + "\nReferee: pat@example.test, 07700 900456\nworked 2015 - 2019\n"));
        await DrainAsync();

        var input = Assert.Single(_llm.Requests, r => r.Purpose == LlmPurpose.Extraction).Input;
        foreach (var secret in new[] { "casey.private@", "7700 900123", "7946 0000", "casey-private-123", "caseyp", "casey.example.test", "01/02/1990",
                     "1234567890123", "pat@example.test", "900456" })
            Assert.DoesNotContain(secret, input, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[LINKEDIN]", input, StringComparison.Ordinal);
        Assert.Contains("2015 - 2019", input, StringComparison.Ordinal); // dates are not phone numbers
        Assert.Contains("Casey Private", input, StringComparison.Ordinal); // names go to NoTraining providers (doc 04 §3.4)
        var document = await InOrgAsync(org.Id, (db, _) => db.CvDocuments.AsNoTracking().SingleAsync());
        Assert.Equal(("fake-model", "extraction.v1", "cv_extraction.v1"), (document.ExtractionModel, document.ExtractionPromptVersion, document.ExtractionSchemaVersion));
    }

    [Fact]
    public async Task Without_a_provider_ai_extraction_waits_without_using_up_attempts()
    {
        _router.Off = true;
        var org = await OrgAsync();
        await ReceiveAsync(org, Pdf(CvText(60)));
        await DrainAsync();
        var job = await InOrgAsync(org.Id, (db, _) => db.PipelineJobs.AsNoTracking().SingleAsync(j => j.Kind == PipelineKinds.DocumentLlmExtract));
        Assert.Equal((PipelineJobStatus.Pending, 0), (job.Status, job.Attempts));
        Assert.True(job.RunAfter > DateTimeOffset.UtcNow.AddMinutes(30));
        Assert.Single(await CandidatesAsync(org)); // the candidate does not wait for the LLM
    }

    // ---- merge and split ----------------------------------------------------------------------------------

    [Fact]
    public async Task Admins_merge_two_candidates_and_split_a_document_back_out_audited()
    {
        var org = await OrgAsync();
        var job = await JobAsync(org, 7);
        var fileA = Pdf(CvText(70, "Dana First\ndana.first@example.test\n"));
        var fileB = Pdf(CvText(71, "Dana F.\ndana.f@example.test\n"));
        var a = await ReceiveAsync(org, fileA, job);
        var b = await ReceiveAsync(org, fileB, job);
        await DrainAsync();
        var (idA, idB) = ((await CandidateOfAsync(org, a))!.Value, (await CandidateOfAsync(org, b))!.Value);
        Assert.NotEqual(idA, idB);

        var recruiter = await _api.CreateUserAsync(org.Id, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.PostAsync($"/api/admin/candidates/{idB}/merge", new { intoId = idA })).StatusCode);

        var admin = await _api.CreateUserAsync(org.Id, Roles.Admin);
        var merged = await admin.Client.PostJsonAsync($"/api/admin/candidates/{idB}/merge", new { intoId = idA });
        Assert.Equal(2, merged.GetProperty("timesReceived").GetInt32());
        Assert.Equal(2, merged.GetProperty("documents").GetArrayLength());
        Assert.Equal(2, merged.GetProperty("applications").GetArrayLength());
        var source = await InOrgAsync(org.Id, (db, _) => db.Candidates.AsNoTracking().SingleAsync(c => c.Id == idB));
        Assert.Equal(idA, source.MergedIntoId); // soft: the merged record is kept
        Assert.Single(await CandidatesAsync(org));
        Assert.True(await InOrgAsync(org.Id, (db, _) => db.AuditLog.AnyAsync(e => e.Action == AuditActions.CandidateMerged && e.EntityId == idB.ToString())));
        Assert.True(await InOrgAsync(org.Id, (db, _) => db.SearchOutbox.AnyAsync(o => o.EntityId == idB && o.Op == SearchOp.Delete)));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync($"/api/admin/candidates/{idB}/merge", new { intoId = idA })).StatusCode);

        // Identity now points at the merged candidate: B's address brings a new CV to A.
        var later = await ReceiveAsync(org, Pdf(CvText(72, "dana.f@example.test\n")));
        await DrainAsync();
        Assert.Equal(idA, await CandidateOfAsync(org, later));

        // Split B's document back out: its applications and identifiers go with it.
        var docB = await InOrgAsync(org.Id, (db, _) => db.Attachments.AsNoTracking().Where(x => x.MessageId == b).Select(x => x.DocumentId!.Value).SingleAsync());
        var split = await admin.Client.PostJsonAsync($"/api/admin/candidates/documents/{docB}/split");
        var newId = split.GetProperty("id").GetGuid();
        Assert.Equal(1, split.GetProperty("timesReceived").GetInt32());
        Assert.Equal(newId, await CandidateOfAsync(org, b));
        Assert.Equal(newId, await InOrgAsync(org.Id, (db, _) => db.CandidateIdentifiers.Where(i => i.ValueNormalized == "dana.f@example.test").Select(i => i.CandidateId).SingleAsync()));
        Assert.True(await InOrgAsync(org.Id, (db, _) => db.AuditLog.AnyAsync(e => e.Action == AuditActions.CandidateSplit)));

        // Another org's admin cannot touch any of it.
        var other = await _api.CreateUserAsync(await _api.CreateOrgAsync(), Roles.Admin);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PostAsync($"/api/admin/candidates/{newId}/merge", new { intoId = idA })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PostAsync($"/api/admin/candidates/documents/{docB}/split")).StatusCode);
    }

    [Fact]
    public async Task Merging_candidates_that_share_an_application_keeps_one_row_with_every_message()
    {
        var org = await OrgAsync();
        var file = Pdf(CvText(80, "Morgan Twin\nmorgan.twin@example.test\n"));
        var first = await ReceiveAsync(org, file);
        await DrainAsync();
        var idA = (await CandidateOfAsync(org, first))!.Value;
        // An admin split created a second candidate for the same document earlier; simulate the duplicate rows directly.
        var idB = await InOrgAsync(org.Id, async (db, sp) =>
        {
            var b = new Candidate { Id = Guid.CreateVersion7(), Code = "C-900001", CodeSeq = 900001, FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow };
            db.Candidates.Add(b);
            var app = await db.Applications.AsNoTracking().SingleAsync();
            var message = new MailMessage { Id = Guid.CreateVersion7(), SourceId = org.SourceB, ProviderMessageId = "dup", ReceivedAt = DateTimeOffset.UtcNow };
            db.MailMessages.Add(message);
            await db.SaveChangesAsync();
            b.Status = CandidateStatus.DoNotContact;
            var dup = new JobApplication
            {
                Id = Guid.CreateVersion7(), CandidateId = b.Id, DocumentId = app.DocumentId, MessageId = message.Id, SourceId = org.SourceB,
                ReceivedAt = message.ReceivedAt, Stage = ApplicationStage.Interview, Attribution = Attribution.Manual,
            };
            db.Applications.Add(dup);
            db.ApplicationMessages.Add(new ApplicationMessage { ApplicationId = dup.Id, MessageId = message.Id });
            await db.SaveChangesAsync();
            return b.Id;
        });

        var admin = await _api.CreateUserAsync(org.Id, Roles.Admin);
        var merged = await admin.Client.PostJsonAsync($"/api/admin/candidates/{idB}/merge", new { intoId = idA });
        var application = Assert.Single(merged.GetProperty("applications").EnumerateArray());
        Assert.Equal(2, application.GetProperty("messages").GetInt32());
        Assert.Equal(2, merged.GetProperty("timesReceived").GetInt32());
        Assert.Equal(("Interview", "Manual"), (application.GetProperty("stage").GetString(), application.GetProperty("attribution").GetString()));
        Assert.Equal("DoNotContact", merged.GetProperty("status").GetString()); // never contactable again by merging
        var entry = await InOrgAsync(org.Id, (db, _) => db.AuditLog.AsNoTracking().SingleAsync(e => e.OrgId == org.Id && e.Action == AuditActions.CandidateMerged));
        Assert.Contains("combinedApplications", entry.DetailsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admins_list_and_dismiss_identity_conflicts()
    {
        var org = await OrgAsync(phoneRegion: "GB");
        await ReceiveAsync(org, Pdf(CvText(90, "x.one@example.test\n")));
        await ReceiveAsync(org, Pdf(CvText(91, "+44 161 496 0999\n")));
        await DrainAsync();
        await ReceiveAsync(org, Pdf(CvText(92, "x.one@example.test\n+44 161 496 0999\n")));
        await DrainAsync();

        var admin = await _api.CreateUserAsync(org.Id, Roles.Admin);
        var conflict = Assert.Single((await admin.Client.GetJsonAsync("/api/admin/candidates/conflicts")).EnumerateArray());
        Assert.Equal("EmailVsPhone", conflict.GetProperty("reason").GetString());
        Assert.False(conflict.ToString().Contains("example.test", StringComparison.Ordinal)); // no contact details in the list
        var id = conflict.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.PostAsync($"/api/admin/candidates/conflicts/{id}/dismiss")).StatusCode);
        Assert.Empty((await admin.Client.GetJsonAsync("/api/admin/candidates/conflicts")).EnumerateArray());
        Assert.Single((await admin.Client.GetJsonAsync("/api/admin/candidates/conflicts?status=Dismissed")).EnumerateArray());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync($"/api/admin/candidates/conflicts/{id}/dismiss")).StatusCode);
    }

    // ---- review hardening (H1, H2, M5) ---------------------------------------------------------------------

    [Fact]
    public async Task A_shared_phone_does_not_join_two_people_who_have_their_own_emails()
    {
        var org = await OrgAsync(phoneRegion: "GB");
        var a = await ReceiveAsync(org, Pdf(CvText(100, "Agency Talent\nfirst.person@example.test\n+44 161 496 0555\n")));
        await DrainAsync();
        var b = await ReceiveAsync(org, Pdf(CvText(101, "Agency Talent\nsecond.person@example.test\n+44 161 496 0555\n")));
        await DrainAsync();

        Assert.NotEqual(await CandidateOfAsync(org, a), await CandidateOfAsync(org, b));
        var conflict = Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CandidateConflicts.AsNoTracking().ToListAsync()));
        Assert.Equal("EmailVsPhone", conflict.Reason);
    }

    [Fact]
    public async Task The_orgs_own_mailbox_in_a_cover_letter_is_nobodys_identity()
    {
        var org = await OrgAsync();
        await ReceiveAsync(org, Pdf(CvText(110, "To: CV@example.test\nDear hiring team\n")));
        await ReceiveAsync(org, Pdf(CvText(111, "To: cv@example.test\nDear hiring team\n")));
        await DrainAsync();
        Assert.Equal(2, (await CandidatesAsync(org)).Count);
        Assert.Empty(await InOrgAsync(org.Id, (db, _) => db.CandidateIdentifiers.AsNoTracking().ToListAsync()));
    }

    [Fact]
    public async Task Several_anonymous_cvs_in_one_email_stay_separate_people()
    {
        var org = await OrgAsync();
        await ReceiveAsync(org, Pdf(CvText(120)), more: [Pdf(CvText(121)), Pdf(CvText(122))]);
        await DrainAsync();
        Assert.Equal(3, (await CandidatesAsync(org)).Count);
    }

    [Fact]
    public async Task Someone_elses_cv_text_with_a_different_email_is_a_new_person_and_flagged()
    {
        var org = await OrgAsync();
        var text = CvText(130);
        var original = await ReceiveAsync(org, Pdf("owner.person@example.test\n" + text));
        await DrainAsync();
        var copy = await ReceiveAsync(org, Pdf("copier.person@example.test\n" + text));
        await DrainAsync();

        var (owner, copier) = (await CandidateOfAsync(org, original), await CandidateOfAsync(org, copy));
        Assert.NotEqual(owner, copier);
        var conflict = Assert.Single(await InOrgAsync(org.Id, (db, _) => db.CandidateConflicts.AsNoTracking().ToListAsync()));
        Assert.Equal((copier!.Value, owner!.Value, "EmailVsSimilarText"), (conflict.CandidateAId, conflict.CandidateBId, conflict.Reason));
    }

    [Fact]
    public async Task A_cv_sent_by_someone_else_is_marked_as_a_third_party_delivery()
    {
        var org = await OrgAsync();
        var file = Pdf(CvText(140, "Pat Own\npat.own@example.test\n"));
        var self = await ReceiveAsync(org, file, from: "Pat.Own@example.test");
        var other = await ReceiveAsync(org, file, from: "recruiter@agency.example.test");
        await DrainAsync();
        var rows = await InOrgAsync(org.Id, (db, _) => db.ApplicationMessages.AsNoTracking().ToListAsync());
        Assert.True(rows.Single(r => r.MessageId == self).FromCandidate);
        Assert.False(rows.Single(r => r.MessageId == other).FromCandidate);
    }

    [Fact]
    public async Task Splitting_a_document_matched_by_a_shared_address_stops_that_address_matching()
    {
        var org = await OrgAsync();
        var first = await ReceiveAsync(org, Pdf(CvText(150, "jobs@agency.example.test\n")));
        var second = await ReceiveAsync(org, Pdf(CvText(151, "jobs@agency.example.test\n")));
        await DrainAsync();
        Assert.Equal(await CandidateOfAsync(org, first), await CandidateOfAsync(org, second)); // no way to tell yet

        var admin = await _api.CreateUserAsync(org.Id, Roles.Admin);
        var doc = await InOrgAsync(org.Id, (db, _) => db.Attachments.AsNoTracking().Where(x => x.MessageId == second).Select(x => x.DocumentId!.Value).SingleAsync());
        await admin.Client.PostJsonAsync($"/api/admin/candidates/documents/{doc}/split");
        Assert.True(await InOrgAsync(org.Id, (db, _) => db.CandidateIdentifiers.AnyAsync(i => i.ValueNormalized == "jobs@agency.example.test" && i.Shared)));

        var third = await ReceiveAsync(org, Pdf(CvText(152, "jobs@agency.example.test\n")));
        await DrainAsync();
        Assert.Equal(3, (await CandidatesAsync(org)).Count);
        Assert.NotEqual(await CandidateOfAsync(org, first), await CandidateOfAsync(org, third));
    }

    public void Dispose()
    {
        _api.Dispose();
        Assert.Empty(_llm.Violations); // every test: nothing contact-like ever reached the provider
    }

    // ---- fakes -------------------------------------------------------------------------------------------

    private static string Normalize(string text) => string.Join(' ', text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Returns the text after the "%%TEXT" line; the "variant" line changes the bytes but not the text.</summary>
    private sealed class FakeExtractor : IDocumentExtractor
    {
        private int _calls;
        public int Calls => _calls;

        public Task<DocumentExtraction> ExtractAsync(byte[] content, int maxPages, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            var raw = Encoding.UTF8.GetString(content);
            var text = raw[(raw.IndexOf("%%TEXT\n", StringComparison.Ordinal) + 7)..];
            var pdf = Encoding.ASCII.GetBytes("%PDF-1.7 sanitized " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)));
            return Task.FromResult(new DocumentExtraction(null, null, "pdf", text, Normalize(text), 1, 1, "en", false, [], pdf));
        }
    }

    /// <summary>Records every request and checks it carries no email address or phone-length digit run (doc 04 §3).</summary>
    private sealed partial class FakeLlm : ILlmProvider
    {
        public ConcurrentQueue<LlmJsonRequest> Requests { get; } = new();
        public ConcurrentQueue<string> Violations { get; } = new();

        [System.Text.RegularExpressions.GeneratedRegex(@"[\w.+-]+@[\w-]+\.[\w.]+|\d(?:[ \-().]*\d){7,}")]
        private static partial System.Text.RegularExpressions.Regex Contact();

        [System.Text.RegularExpressions.GeneratedRegex(@"^(?:19|20)\d\d\s*[-–]\s*(?:19|20)\d\d$")]
        private static partial System.Text.RegularExpressions.Regex YearRange();
        /// <summary>A schema-valid extraction answer; tests may answer differently through <see cref="Answer"/>.</summary>
        public const string DefaultExtraction = """
            {"full_name":null,"language_of_cv":"en","headline":"Software engineer","summary":"Builds services.","target_roles":["software engineer"],
             "total_years_experience":6,"location":{"city":null,"country":null},
             "experience":[{"title":"Engineer","title_normalized":"software engineer","seniority":"mid","company":"Example Ltd","industry":null,
               "start":"2019-01","end":null,"is_current":true,"summary":"Builds services in C# and PostgreSQL."}],
             "education":[{"level":"Bachelor","degree":"BSc","field":"Computer Science","institution":"Example University","graduation_year":2018}],
             "skills":[{"name":"C#","category":"technical","years":6},{"name":"PostgreSQL","category":"technical","years":4}],
             "languages":[{"language":"English","proficiency":"Fluent"}],"certifications":[],"links_present":[],"extraction_warnings":[]}
            """;

        public const string DefaultFit = """{"criteria":[],"summary":"Relevant experience.","strengths":["C#"],"gaps":[],"interview_questions":[]}""";

        public Func<LlmJsonRequest, string?>? Answer { get; set; }

        /// <summary>The document type check (ADR 0027): "cv" unless a test decides otherwise.</summary>
        public Func<LlmJsonRequest, string>? Type { get; set; }
        public string Id => "fake";
        public LlmDataPolicy DataPolicy { get; set; } = LlmDataPolicy.NoTraining;

        public Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            foreach (System.Text.RegularExpressions.Match m in Contact().Matches(request.Input))
                if (!YearRange().IsMatch(m.Value)) Violations.Enqueue(m.Value); // "2015 - 2019" is a date, not a phone
            var json = request.SchemaName == "doc_type.v1"
                ? $$"""{"type":"{{Type?.Invoke(request) ?? "cv"}}"}"""
                : Answer?.Invoke(request) ?? (request.SchemaName == "fit_assessment.v1" ? DefaultFit : DefaultExtraction);
            var value = (T)(object)JsonDocument.Parse(json).RootElement.Clone();
            return Task.FromResult(new LlmResult<T>(value, "fake-model", request.Input.Length / 4, 10));
        }

        public Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct) => throw new NotSupportedException();
        public Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Router(ILlmProvider provider) : ILlmProviderRouter
    {
        public bool Off { get; set; }
        public Task<ILlmProvider?> ProviderForAsync(string purpose, CancellationToken ct) => Task.FromResult(Off ? null : provider);
    }

    private sealed class CleanScanner : IVirusScanner
    {
        public Task<ScanVerdict> ScanAsync(byte[] content, CancellationToken ct) => Task.FromResult(new ScanVerdict(true, null));
    }

    private sealed class FakeMailbox : IMailSource
    {
        public ConcurrentDictionary<string, List<(RemoteAttachment Meta, byte[] Bytes)>> Messages { get; } = new();
        public MailSourceKind Kind => MailSourceKind.Graph;
        public Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RemoteAttachment>>(Messages[messageId].Select(m => m.Meta).ToList());
        public Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream(Messages[messageId].Single(m => m.Meta.Id == attachmentId).Bytes));
        public Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct) => Task.FromResult(new ConnectionTestResult(true, "ok"));
    }

}
