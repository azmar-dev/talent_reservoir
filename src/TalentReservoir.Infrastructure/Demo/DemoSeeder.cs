using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Backlog;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.Infrastructure.Demo;

/// <summary>
/// Fills an org with SYNTHETIC candidates for local review and e2e tests (rule 8: no real CVs): three open jobs with
/// rule-based rubrics, generated text-only PDFs in cv-clean, extractions, profiles, applications (some unassigned).
/// Scoring is queued for the Worker. Development only; runs once per org (marked by its demo mail source).
/// </summary>
public sealed class DemoSeeder(
    AppDbContext db, ITenantContext tenant, IIdGenerator ids, IClock clock, IObjectStore store, CandidateLocks locks,
    JobCodeAllocator jobCodes, ProfileBuilder profiles, CandidateRecords records, PipelineScheduler scheduler)
{
    public const string SourceName = "Demo mailbox (synthetic)";
    public const string BacklogSourceName = "Demo historical mailbox (synthetic)";

    private static readonly string[] First = ["Avery", "Jordan", "Riley", "Morgan", "Casey", "Taylor", "Rowan", "Quinn", "Emerson", "Hayden",
        "Sasha", "Kai", "Noor", "Daria", "Milan", "Ilya", "Lena", "Omar", "Rania", "Tomas", "Yara", "Bilal", "Hana", "Soren", "Aziz"];
    private static readonly string[] Last = ["Ashdown", "Brightwell", "Carrow", "Dunmore", "Ellery", "Fairbank", "Greaves", "Holloway",
        "Ingram", "Jessop", "Kerrigan", "Larkin", "Mowbray", "Northcott", "Oakes", "Pemberton", "Quarry", "Redfern", "Stanmore", "Thorne"];
    private static readonly string[] Levels = ["Diploma", "Bachelor", "Bachelor", "Master", "PhD"];
    private static readonly string[] Proficiencies = ["Intermediate", "Professional", "Fluent", "Native"];
    private static readonly string[] SecondLanguages = ["Arabic", "Kurdish", "French", "German"];
    private static readonly ApplicationStage[] Stages = [ApplicationStage.New, ApplicationStage.New, ApplicationStage.New, ApplicationStage.Shortlisted, ApplicationStage.Interview];
    private static readonly string[] Cities = ["Northbridge", "Riverton", "Eastvale", "Westmoor", "Lakeside"];

    private sealed record Track(string Title, string Normalized, string[] Skills, string Field, string Industry);

    private static readonly Track[] Tracks =
    [
        new("Accountant", "accountant", ["IFRS", "Microsoft Excel", "ERPNext", "Payroll", "Financial Reporting", "Auditing"], "Accounting", "Finance"),
        new("Software Engineer", "software engineer", ["C#", "SQL", "React", "TypeScript", "Docker", "Python"], "Computer Science", "Software"),
        new("HR Officer", "hr officer", ["Recruitment", "Onboarding", "Payroll", "Employee Relations", "Microsoft Excel"], "Human Resources", "Services"),
        new("Data Analyst", "data analyst", ["SQL", "Power BI", "Python", "Microsoft Excel", "Statistics"], "Statistics", "Consulting"),
        new("Civil Engineer", "civil engineer", ["AutoCAD", "Project Management", "Site Supervision", "Quantity Surveying"], "Civil Engineering", "Construction"),
    ];

    private static readonly (string Title, int Track, Rubric Rubric)[] Jobs =
    [
        ("Senior Accountant (demo)", 0, new Rubric { Criteria =
        [
            new RubricCriterion { Id = "c1", Kind = RubricKind.Skill, Value = "IFRS", Importance = RubricImportance.Must, Weight = 3 },
            new RubricCriterion { Id = "c2", Kind = RubricKind.YearsExperience, Min = 5, Importance = RubricImportance.Must, Weight = 2 },
            new RubricCriterion { Id = "c3", Kind = RubricKind.Skill, Value = "ERPNext", Importance = RubricImportance.Nice, Weight = 1 },
            new RubricCriterion { Id = "c4", Kind = RubricKind.Education, MinLevel = "Bachelor", Importance = RubricImportance.Nice, Weight = 1 },
        ] }),
        ("Software Engineer (demo)", 1, new Rubric { Criteria =
        [
            new RubricCriterion { Id = "c1", Kind = RubricKind.Skill, Value = "C#", Importance = RubricImportance.Must, Weight = 3 },
            new RubricCriterion { Id = "c2", Kind = RubricKind.Skill, Value = "SQL", Importance = RubricImportance.Must, Weight = 2 },
            new RubricCriterion { Id = "c3", Kind = RubricKind.YearsExperience, Min = 3, Importance = RubricImportance.Nice, Weight = 1 },
            new RubricCriterion { Id = "c4", Kind = RubricKind.Language, Value = "English", MinLevel = "Professional", Importance = RubricImportance.Nice, Weight = 1 },
        ] }),
        ("HR Officer (demo)", 2, new Rubric { Criteria =
        [
            new RubricCriterion { Id = "c1", Kind = RubricKind.Skill, Value = "Recruitment", Importance = RubricImportance.Must, Weight = 2 },
            new RubricCriterion { Id = "c2", Kind = RubricKind.YearsExperience, Min = 2, Importance = RubricImportance.Nice, Weight = 1 },
        ] }),
    ];

    /// <summary>Seeds <paramref name="count"/> candidates into the current tenant. False when the org was seeded before.</summary>
    public async Task<bool> SeedAsync(int count, int seed, CancellationToken ct)
    {
        if (await db.MailSources.AnyAsync(s => s.Name == SourceName, ct)) return false;
        var rng = new Random(seed);
        var now = clock.UtcNow;
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == tenant.OrgId, ct);
        var settings = OrgSettings.FromJson(org.SettingsJson);

        var source = new MailSource
        {
            Id = ids.NewId(), Name = SourceName, Kind = MailSourceKind.Graph, Address = "cv-demo@example.test", Enabled = false, Mode = MailSourceMode.Live,
            CreatedAt = now,
        };
        db.MailSources.Add(source);
        var jobIds = new List<Guid>();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            foreach (var (title, _, rubric) in Jobs)
            {
                var seq = await jobCodes.NextAsync(settings.JobCodePrefix, now.Year, ct);
                var job = new Job
                {
                    Id = ids.NewId(), Code = JobCode.Format(settings.JobCodePrefix, now.Year, seq), CodePrefix = settings.JobCodePrefix, CodeYear = now.Year,
                    CodeSeq = seq, Title = title, Department = "Demo", Location = Cities[0], Status = JobStatus.Open, OpensAt = now.AddDays(-60),
                    ClosesAt = now.AddDays(30), RubricJson = rubric.Normalized().ToJson(), CreatedAt = now,
                };
                db.Jobs.Add(job);
                jobIds.Add(job.Id);
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        var applications = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var trackIndex = rng.Next(Tracks.Length);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await locks.LockOrgAsync(ct);
            var index = i;
            var (candidate, document, name, email, received) = await AddCandidateAsync(rng, i, Tracks[trackIndex], null,
                () =>
                {
                    var at = now.AddHours(-rng.Next(1, 24 * 60));
                    return index < 3 ? now.AddHours(-rng.Next(1, 20)) : at; // something new today
                }, now, ct);

            // Applicants of a matching job, an unrelated one now and then, or none (the unassigned inbox).
            var roll = rng.Next(10);
            Guid? jobId = roll < 2 ? null : trackIndex < Jobs.Length && roll < 9 ? jobIds[trackIndex] : jobIds[rng.Next(jobIds.Count)];
            var message = new MailMessage
            {
                Id = ids.NewId(), SourceId = source.Id, ProviderMessageId = "demo-" + Guid.NewGuid().ToString("N"), ReceivedAt = received,
                FromAddress = email, FromName = name, AttachmentCount = 1, CreatedAt = received, ProcessedAt = received,
                Subject = jobId is { } j ? $"Application {await db.Jobs.Where(x => x.Id == j).Select(x => x.Code).SingleAsync(ct)} - {name}" : $"CV - {name}",
                JobId = jobId, JobMatch = jobId is null ? JobMatch.None : JobMatch.Exact,
            };
            db.MailMessages.Add(message);
            var application = new JobApplication
            {
                Id = ids.NewId(), CandidateId = candidate.Id, JobId = jobId, DocumentId = document.Id, MessageId = message.Id, SourceId = source.Id,
                ReceivedAt = received, Attribution = jobId is null ? Attribution.Unassigned : Attribution.Exact, CreatedAt = received, UpdatedAt = received,
                Stage = jobId is null ? ApplicationStage.New : Stages[rng.Next(Stages.Length)],
            };
            db.Applications.Add(application);
            db.ApplicationMessages.Add(new ApplicationMessage { ApplicationId = application.Id, MessageId = message.Id, FromCandidate = true, CreatedAt = received });
            await db.SaveChangesAsync(ct);
            await records.RefreshAsync(candidate, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            await profiles.RebuildAsync(candidate.Id, ct);
            if (jobId is not null) applications.Add(application.Id);
        }
        foreach (var id in applications)
            await scheduler.EnqueueAsync(PipelineKinds.ApplicationScore, id, PipelinePriority.Live, ct); // rules-only rubrics: the Worker scores them
        return true;
    }

    /// <summary>
    /// A synthetic historical mailbox for Admin → Backlog (doc 10 Phase 9): <paramref name="count"/> backlog emails over
    /// the past year for 8 hidden jobs (<see cref="SyntheticBacklog"/>), each already processed into a candidate and an
    /// unassigned application, ready for clustering and attribution. Null when the org has one already.
    /// </summary>
    /// <param name="start">Tests: a fixed first month, so the same emails can be generated again as the hidden truth.</param>
    public async Task<int?> SeedBacklogAsync(int count, int seed, CancellationToken ct, DateTimeOffset? start = null)
    {
        if (await db.MailSources.AnyAsync(s => s.Name == BacklogSourceName, ct)) return null;
        var rng = new Random(seed);
        var now = clock.UtcNow;
        var source = new MailSource
        {
            Id = ids.NewId(), Name = BacklogSourceName, Kind = MailSourceKind.Graph, Address = "cv-history@example.test", Enabled = false,
            Mode = MailSourceMode.Backfill, BackfillBefore = now, CreatedAt = now,
        };
        db.MailSources.Add(source);
        await db.SaveChangesAsync(ct);
        var emails = SyntheticBacklog.Generate(count, start ?? now.AddMonths(-13), seed);
        for (var i = 0; i < emails.Count; i++)
        {
            var e = emails[i];
            var (title, _, _, _) = SyntheticBacklog.Jobs[e.Job >= 0 ? e.Job : rng.Next(SyntheticBacklog.Jobs.Length)];
            var track = Tracks.FirstOrDefault(t => t.Title == title) ?? Tracks[rng.Next(Tracks.Length)];
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await locks.LockOrgAsync(ct);
            var (candidate, document, name, email, _) = await AddCandidateAsync(rng, 100_000 + i, track, title, () => e.ReceivedAt, now, ct, e.FromName);
            var message = new MailMessage
            {
                Id = ids.NewId(), SourceId = source.Id, ProviderMessageId = "history-" + Guid.NewGuid().ToString("N"), ReceivedAt = e.ReceivedAt,
                FromAddress = email, FromName = name, AttachmentCount = 1, CreatedAt = now, ProcessedAt = now, Subject = e.Subject,
                SubjectKey = SubjectKey.From(e.Subject, name), IsBacklog = true,
            };
            db.MailMessages.Add(message);
            var application = new JobApplication
            {
                Id = ids.NewId(), CandidateId = candidate.Id, DocumentId = document.Id, MessageId = message.Id, SourceId = source.Id,
                ReceivedAt = e.ReceivedAt, Attribution = Attribution.Unassigned, CreatedAt = now, UpdatedAt = now,
            };
            db.Applications.Add(application);
            db.ApplicationMessages.Add(new ApplicationMessage { ApplicationId = application.Id, MessageId = message.Id, FromCandidate = true, CreatedAt = now });
            await db.SaveChangesAsync(ct);
            await records.RefreshAsync(candidate, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            await profiles.RebuildAsync(candidate.Id, ct);
        }
        return emails.Count;
    }

    /// <summary>
    /// One synthetic candidate with a generated CV PDF in cv-clean, its validated extraction and email identity, inside
    /// the caller's transaction (which holds the candidate lock). <paramref name="title"/> overrides the track's title.
    /// </summary>
    /// <param name="receivedAt">Drawn after the CV is generated, so the same seed always gives the same data.</param>
    private async Task<(Candidate Candidate, CvDocument Document, string Name, string Email, DateTimeOffset Received)> AddCandidateAsync(
        Random rng, int index, Track track, string? title, Func<DateTimeOffset> receivedAt, DateTimeOffset now, CancellationToken ct, string? fullName = null)
    {
        var name = fullName ?? $"{First[rng.Next(First.Length)]} {Last[rng.Next(Last.Length)]}";
        var years = Math.Round((decimal)(rng.NextDouble() * 14 + 0.5), 1);
        var city = Cities[rng.Next(Cities.Length)];
        var skills = track.Skills.OrderBy(_ => rng.Next()).Take(rng.Next(2, track.Skills.Length + 1)).ToList();
        var level = Levels[rng.Next(Levels.Length)];
        var languages = new List<CvLanguage> { new() { Language = "English", Proficiency = Proficiencies[rng.Next(Proficiencies.Length)] } };
        if (rng.Next(2) == 0) languages.Add(new CvLanguage { Language = SecondLanguages[rng.Next(SecondLanguages.Length)], Proficiency = "Native" });
        var since = now.Year - (int)Math.Ceiling(years);
        if (title is not null) track = track with { Title = title, Normalized = title.ToLowerInvariant() };
        var profile = new CvProfile
        {
            FullName = name, Headline = $"{(years >= 7 ? "Senior " : "")}{track.Title} · {years.ToString("0.#", CultureInfo.InvariantCulture)} yrs · {string.Join(", ", skills.Take(2))}",
            Summary = $"{track.Title} with experience in {string.Join(", ", skills)}.", TotalYearsExperience = years,
            Location = new CvLocation { City = city, Country = "Demoland" },
            Experience =
            [
                new CvExperience { Title = (years >= 7 ? "Senior " : "") + track.Title, TitleNormalized = track.Normalized, Company = "Example Works Ltd", Industry = track.Industry,
                    Start = (now.Year - 2).ToString(CultureInfo.InvariantCulture), IsCurrent = true, Summary = $"Leads {track.Normalized} work using {skills[0]}." },
                new CvExperience { Title = track.Title, TitleNormalized = track.Normalized, Company = "Sample Group", Industry = track.Industry,
                    Start = since.ToString(CultureInfo.InvariantCulture), End = (now.Year - 2).ToString(CultureInfo.InvariantCulture), Summary = $"Worked with {string.Join(" and ", skills.Skip(1).Take(2))}." },
            ],
            Education = [new CvEducation { Level = level, Degree = level + " degree", Field = track.Field, Institution = "Example University", GraduationYear = since - 1 }],
            Skills = [.. skills.Select(s => new CvSkill { Name = s, Category = "technical" })],
            Languages = languages,
        };
        var email = $"{name.ToLowerInvariant().Replace(' ', '.')}.{index}@example.test";
        var lines = new List<string>
        {
            name, profile.Headline!, $"{city}, Demoland  |  {email}", "", "SUMMARY", profile.Summary!, "", "EXPERIENCE",
        };
        lines.AddRange(profile.Experience.Select(e => $"{e.Title}, {e.Company} ({e.Start}-{(e.IsCurrent ? "present" : e.End)}): {e.Summary}"));
        lines.AddRange(["", "EDUCATION", $"{level} in {track.Field}, Example University ({since - 1})", "", "SKILLS", string.Join(", ", skills), "",
            "LANGUAGES", string.Join(", ", languages.Select(l => $"{l.Language} ({l.Proficiency})")), "", "Synthetic CV generated for testing. Not a real person."]);
        var text = string.Join('\n', lines);
        var pdf = Pdf(lines);
        var pdfSha = SHA256.HashData(pdf);
        var key = StoredFile.KeyFor(tenant.OrgId, pdfSha);
        await using (var body = new MemoryStream(pdf, writable: false))
            await store.PutAsync(Buckets.Clean, key, body, "application/pdf", ct);
        var received = receivedAt();
        db.StoredFiles.Add(new StoredFile { Sha256 = pdfSha, SizeBytes = pdf.Length, MimeDetected = "application/pdf", OriginalExt = "pdf", Tier = StorageTier.Clean,
            ObjectKey = key, AvStatus = AvStatus.Clean, AvScannedAt = received, CreatedAt = received });
        var textSha = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        var document = new CvDocument
        {
            Id = ids.NewId(), FileSha256 = pdfSha, SanitizedPdfSha256 = pdfSha, TextSha256 = textSha, TextNormalizedSha256 = textSha, Kind = "pdf",
            PageCount = 1, PagesProcessed = 1, Language = "en", TextContent = text, TextNormalizedLength = text.Length,
            ExtractionJson = profile.ToJson(), ExtractionModel = "synthetic", ExtractionPromptVersion = "demo", ExtractionSchemaVersion = "cv_profile.v1",
            ExtractedAt = received, ExtractionStatus = ExtractionStatus.Done, DocType = DocumentType.Cv, DocTypeBy = "demo", GeneralQualityScore = (short)rng.Next(45, 95), CreatedAt = received,
        };
        document.SetSimhash(BitConverter.ToInt64(textSha, 0));
        db.CvDocuments.Add(document);
        var seq = await locks.NextCodeAsync(ct);
        var candidate = new Candidate
        {
            Id = ids.NewId(), Code = CandidateLocks.CodeFor(seq), CodeSeq = seq, FullName = name, PrimaryEmail = email, PrimaryDocumentId = document.Id,
            FirstSeenAt = received, LastSeenAt = received, TimesReceived = 1, CreatedAt = received, UpdatedAt = now,
            Tags = rng.Next(6) == 0 ? ["referral"] : [],
        };
        db.Candidates.Add(candidate);
        await db.SaveChangesAsync(ct);
        document.CandidateId = candidate.Id;
        db.CandidateIdentifiers.Add(new CandidateIdentifier { CandidateId = candidate.Id, Kind = IdentifierKind.Email, ValueNormalized = email, SourceDocumentId = document.Id, CreatedAt = received });
        return (candidate, document, name, email, received);
    }

    /// <summary>A one-page, text-only PDF (Helvetica, ASCII). Made here, never parsed here (rule 1 concerns untrusted files).</summary>
    public static byte[] Pdf(IEnumerable<string> lines)
    {
        static string Escape(string s) => new([.. s.Select(c => c switch
        {
            >= ' ' and <= '~' => c,
            '·' or '–' or '—' => '-',
            _ => '?',
        })]);
        var content = new StringBuilder("BT /F1 11 Tf 14 TL 56 780 Td\n");
        var first = true;
        foreach (var raw in lines)
        {
            foreach (var line in Wrap(Escape(raw), 90))
            {
                if (!first) content.Append("T*\n");
                first = false;
                content.Append('(').Append(line.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal)).Append(") Tj\n");
            }
        }
        content.Append("ET");
        var stream = content.ToString();
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) pdf.Append(CultureInfo.InvariantCulture, $"{o:D10} 00000 n \n");
        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        if (text.Length == 0) { yield return ""; yield break; }
        var line = new StringBuilder();
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + word.Length + 1 > width) { yield return line.ToString(); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) yield return line.ToString();
    }
}
