using TalentReservoir.Application.Sorting;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Candidates;

public sealed record ContactRow(string Kind, string Value);
public sealed record CandidateSkillRow(Guid SkillId, string Name, decimal? Years, string Source);
public sealed record ExperienceRow(string Title, string? Company, string? Industry, string? Seniority, string? Start, string? End, bool IsCurrent, string? Summary, string Source);
public sealed record EducationRow(string Level, string? Degree, string? Field, string? Institution, int? GraduationYear, string Source);
public sealed record LanguageRow(string Language, string Proficiency, string Source);
public sealed record CertificationRow(string Name, string? Issuer, int? Year, string Source);
/// <summary>A CV version. <c>File</c> is Available, Archived or Purged (doc 03 §8: purged files keep their data).</summary>
/// <summary>DocType: Cv, Supporting or Business (ADR 0027); the candidate page shows non-CVs under Other documents.</summary>
public sealed record DocumentRow(Guid Id, DateTimeOffset CreatedAt, string Kind, int PageCount, bool OcrUsed, bool IsPrimary, string File, string ExtractionStatus,
    string DocType, string? FileName);

public sealed record CandidateDetail(
    Guid Id, string Code, string? FullName, string? Headline, string? LocationCity, string? LocationCountry, decimal? YearsExperience,
    string? EducationLevel, string Status, string[] Tags, int TimesReceived, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt,
    short? GeneralQualityScore, Guid? MergedIntoId, string[] ManualFields, bool CanEdit,
    List<ContactRow> Contacts, List<CandidateSkillRow> Skills, List<ExperienceRow> Experience, List<EducationRow> Education,
    List<LanguageRow> Languages, List<CertificationRow> Certifications, List<DocumentRow> Documents);

public sealed record CandidateApplicationRow(
    Guid Id, Guid CandidateId, Guid? JobId, string? JobCode, string? JobTitle, Guid DocumentId, DateTimeOffset ReceivedAt, string SourceName,
    string Attribution, float? AttributionConfidence, string Stage, string? SuggestedStage, string? SuggestedBy, DateTimeOffset? SuggestedAt,
    int? FitScore, int? FitRating, bool KnockoutFailed, int Messages);

public sealed record EmailRow(Guid MessageId, DateTimeOffset ReceivedAt, string SourceName, string? Subject, bool FromCandidate, string? JobCode);
public sealed record NoteRow(Guid Id, Guid AuthorId, string AuthorName, string Body, DateTimeOffset CreatedAt, bool CanDelete);
public sealed record ActivityRow(DateTimeOffset At, string Action, string? UserName, string? EntityType, string? Details);

/// <summary>A row of the unassigned inbox (doc 08 /inbox/unassigned): an application with no job yet.</summary>
/// <param name="City">The candidate's city of residence, when the CV gives one (or a person entered it).</param>
public sealed record InboxRow(Guid ApplicationId, Guid CandidateId, string CandidateCode, string? CandidateName, string? Headline, string? City,
    DateTimeOffset ReceivedAt, string SourceName, string? Subject, int Messages, bool Backlog,
    Guid? SuggestedJobId, string? SuggestedJobTitle, float? Confidence, string? Reason);

/// <summary>Which unassigned applications to list: all, historical mail only, live mail only, or those with an AI suggestion.</summary>
public enum InboxFilter { All, Backlog, Live, Suggested }

/// <summary>What the unassigned inbox can be sorted by. Default: Received, or Confidence on the Suggested tab.</summary>
public enum InboxSort { Received, Candidate, Subject, Confidence, City }

/// <summary>Sources: the mailboxes (id and name only), for the mailbox filter. Cities: the cities of residence among
/// unassigned candidates (most common first), for the city filter.</summary>
public sealed record InboxPage(List<InboxRow> Rows, int Total, List<InboxSource> Sources, List<InboxCity> Cities);

public sealed record InboxCity(string Name, int Count);

public sealed record InboxSource(Guid Id, string Name);

/// <summary>Narrows the unassigned inbox: text in the name, code, headline, city, email, sender or subject; one mailbox;
/// a received-date range; one city of residence (case-insensitive).</summary>
public sealed record InboxQuery(string? Text = null, Guid? SourceId = null, DateOnly? From = null, DateOnly? To = null, string? City = null)
{
    public const int MaxText = 200;
    public const int MaxCity = 120;
}

public sealed record BulkResult(int Assigned, int Skipped);

/// <summary>A job's applicant (doc 08 applicants tab, kanban by stage).</summary>
public sealed record ApplicantRow(Guid ApplicationId, Guid CandidateId, string CandidateCode, string? CandidateName, string? Headline,
    decimal? YearsExperience, DateTimeOffset ReceivedAt, string Attribution, string Stage, string? SuggestedStage, int? FitScore, int? FitRating,
    bool KnockoutFailed, string CandidateStatus);

public sealed record CandidateEdit(string? FullName, string? Headline, string? LocationCity, string? LocationCountry, decimal? YearsExperience,
    EducationLevel? EducationLevel, CandidateStatus Status, string[] Tags);

public enum WorkspaceError { None, NotFound, Forbidden, Conflict, NoDocument, FileGone }

/// <summary>
/// The candidate screens (doc 08): profile, CV versions, applications, emails, notes and activity, plus stage changes,
/// manual applications and the unassigned inbox. Access follows doc 06 §6: Admins and Recruiters see every candidate;
/// a HiringManager sees a candidate only through an application to one of their jobs, and only those applications.
/// </summary>
public sealed class CandidateWorkspace(
    AppDbContext db, IClock clock, IIdGenerator ids, AuditLog audit, CandidateRecords records, SkillCatalog skills, PipelineScheduler scheduler,
    CandidateLocks locks, ITenantContext tenant)
{
    public const int MaxInbox = 200;
    public const int MaxApplicants = 1000;
    public const int MaxActivity = 200;

    /// <summary>The jobs a HiringManager may see; null for Admins and Recruiters (everything).</summary>
    public async Task<List<Guid>?> JobScopeAsync(JobViewer viewer, CancellationToken ct) => viewer.SeesAllJobs
        ? null
        : await db.UserJobAccess.AsNoTracking().Where(a => a.UserId == viewer.UserId).Select(a => a.JobId).ToListAsync(ct);

    /// <summary>Whether the viewer may open this candidate at all.</summary>
    public async Task<bool> CanSeeAsync(Guid candidateId, List<Guid>? scope, CancellationToken ct) =>
        await db.Candidates.AnyAsync(c => c.Id == candidateId, ct)
        && (scope is null || await db.Applications.AnyAsync(a => a.CandidateId == candidateId && a.JobId != null && scope.Contains(a.JobId.Value), ct));

    private IQueryable<JobApplication> VisibleApplications(Guid candidateId, List<Guid>? scope) => scope is null
        ? db.Applications.Where(a => a.CandidateId == candidateId)
        : db.Applications.Where(a => a.CandidateId == candidateId && a.JobId != null && scope.Contains(a.JobId.Value));

    public async Task<CandidateDetail?> GetAsync(Guid id, List<Guid>? scope, CancellationToken ct)
    {
        if (!await CanSeeAsync(id, scope, ct)) return null;
        var c = await db.Candidates.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var contacts = await db.CandidateIdentifiers.AsNoTracking().Where(i => i.CandidateId == id && !i.Shared).OrderBy(i => i.Kind).ThenBy(i => i.CreatedAt)
            .Select(i => new ContactRow(i.Kind.ToString(), i.ValueNormalized)).ToListAsync(ct);
        var skillRows = await db.CandidateSkills.AsNoTracking().Where(s => s.CandidateId == id)
            .Join(db.Skills, s => s.SkillId, k => k.Id, (s, k) => new { s.SkillId, k.Name, s.Years, s.Source }).OrderBy(s => s.Name).ToListAsync(ct);
        var experience = await db.CandidateExperience.AsNoTracking().Where(x => x.CandidateId == id).OrderBy(x => x.Ordinal)
            .Select(x => new ExperienceRow(x.Title, x.Company, x.Industry, x.Seniority, x.StartDate, x.EndDate, x.IsCurrent, x.Summary, x.Source.ToString())).ToListAsync(ct);
        var education = await db.CandidateEducation.AsNoTracking().Where(x => x.CandidateId == id).OrderByDescending(x => x.GraduationYear)
            .Select(x => new EducationRow(x.Level, x.Degree, x.Field, x.Institution, x.GraduationYear, x.Source.ToString())).ToListAsync(ct);
        var languages = await db.CandidateLanguages.AsNoTracking().Where(x => x.CandidateId == id).OrderBy(x => x.Language)
            .Select(x => new LanguageRow(x.Language, x.Proficiency, x.Source.ToString())).ToListAsync(ct);
        var certifications = await db.CandidateCertifications.AsNoTracking().Where(x => x.CandidateId == id).OrderByDescending(x => x.Year)
            .Select(x => new CertificationRow(x.Name, x.Issuer, x.Year, x.Source.ToString())).ToListAsync(ct);

        // A HiringManager sees only the CV versions sent to their jobs.
        var documentIds = scope is null
            ? await db.CvDocuments.AsNoTracking().Where(d => d.CandidateId == id).Select(d => d.Id).ToListAsync(ct)
            : await VisibleApplications(id, scope).Select(a => a.DocumentId).Distinct().ToListAsync(ct);
        var documents = await db.CvDocuments.AsNoTracking().Where(d => documentIds.Contains(d.Id))
            .GroupJoin(db.StoredFiles, d => d.SanitizedPdfSha256, f => f.Sha256, (d, f) => new { d, f })
            .SelectMany(x => x.f.DefaultIfEmpty(), (x, f) => new
            {
                x.d.Id, x.d.CreatedAt, x.d.Kind, x.d.PageCount, x.d.OcrUsed, x.d.ExtractionStatus, x.d.DocType, Tier = f == null ? (StorageTier?)null : f.Tier,
                FileName = db.Attachments.Where(a => a.DocumentId == x.d.Id).OrderBy(a => a.CreatedAt).Select(a => a.FileName).FirstOrDefault(),
            })
            .OrderByDescending(d => d.CreatedAt).ToListAsync(ct);

        // A HiringManager sees how often the person applied to their jobs only, and no staff tags (ADR 0014).
        var (tags, times, firstSeen, lastSeen) = (c.Tags, c.TimesReceived, c.FirstSeenAt, c.LastSeenAt);
        if (scope is not null)
        {
            var seen = await VisibleApplications(id, scope).Join(db.ApplicationMessages, a => a.Id, m => m.ApplicationId, (a, m) => m.MessageId)
                .Join(db.MailMessages, m => m, x => x.Id, (m, x) => new { x.Id, x.ReceivedAt }).Distinct().ToListAsync(ct);
            (tags, times) = ([], seen.Count);
            if (seen.Count > 0) (firstSeen, lastSeen) = (seen.Min(x => x.ReceivedAt), seen.Max(x => x.ReceivedAt));
        }

        return new CandidateDetail(c.Id, c.Code, c.FullName, c.Headline, c.LocationCity, c.LocationCountry, c.YearsExperience,
            c.HighestEducationLevel?.ToString(), c.Status.ToString(), tags, times, firstSeen, lastSeen,
            scope is null ? c.GeneralQualityScore : null, c.MergedIntoId, c.ManualFields, CanEdit: scope is null && c.MergedIntoId is null,
            contacts, [.. skillRows.Select(s => new CandidateSkillRow(s.SkillId, s.Name, s.Years, s.Source.ToString()))], experience, education, languages, certifications,
            [.. documents.Select(d => new DocumentRow(d.Id, d.CreatedAt, d.Kind, d.PageCount, d.OcrUsed, d.Id == c.PrimaryDocumentId, FileState(d.Tier), d.ExtractionStatus.ToString(),
                d.DocType == DocumentType.Unclassified ? nameof(DocumentType.Cv) : d.DocType.ToString(), d.FileName))]);
    }

    public static string FileState(StorageTier? tier) => tier switch
    {
        StorageTier.Clean => "Available",
        StorageTier.Archive => "Archived",
        _ => "Purged",
    };

    /// <summary>The sanitized PDF's object key for a CV version the viewer may see (users never get originals, rule 2).</summary>
    public async Task<(WorkspaceError Error, StoredFile? File)> PdfAsync(Guid candidateId, Guid documentId, List<Guid>? scope, CancellationToken ct)
    {
        if (!await CanSeeAsync(candidateId, scope, ct)) return (WorkspaceError.NotFound, null);
        var allowed = scope is null
            ? await db.CvDocuments.AnyAsync(d => d.Id == documentId && d.CandidateId == candidateId, ct)
            : await VisibleApplications(candidateId, scope).AnyAsync(a => a.DocumentId == documentId, ct);
        if (!allowed) return (WorkspaceError.NotFound, null);
        var sha = await db.CvDocuments.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.SanitizedPdfSha256).SingleAsync(ct);
        var file = await db.StoredFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Sha256 == sha, ct);
        if (file is null || file.Tier == StorageTier.Purged) return (WorkspaceError.FileGone, null);
        audit.Record(AuditActions.CvViewed, "candidate", candidateId.ToString(), new { document = documentId });
        await db.SaveChangesAsync(ct);
        return (WorkspaceError.None, file); // archived files are read back transparently (doc 03 §8)
    }

    public async Task<List<CandidateApplicationRow>> ApplicationsAsync(Guid candidateId, List<Guid>? scope, CancellationToken ct)
    {
        var rows = await VisibleApplications(candidateId, scope).AsNoTracking()
            .GroupJoin(db.Jobs, a => a.JobId, j => j.Id, (a, j) => new { a, j })
            .SelectMany(x => x.j.DefaultIfEmpty(), (x, j) => new { x.a, Code = j == null ? null : j.Code, Title = j == null ? null : j.Title })
            .Join(db.MailSources, x => x.a.SourceId, s => s.Id, (x, s) => new { x.a, x.Code, x.Title, Source = s.Name })
            .OrderByDescending(x => x.a.ReceivedAt)
            .Select(x => new
            {
                x.a, x.Code, x.Title, x.Source,
                Messages = db.ApplicationMessages.Count(m => m.ApplicationId == x.a.Id),
                SuggestedBy = db.Users.Where(u => u.Id == x.a.SuggestedBy).Select(u => u.DisplayName).FirstOrDefault(),
            })
            .ToListAsync(ct);
        return [.. rows.Select(x => new CandidateApplicationRow(x.a.Id, x.a.CandidateId, x.a.JobId, x.Code, x.Title, x.a.DocumentId, x.a.ReceivedAt, x.Source,
            x.a.Attribution.ToString(), x.a.AttributionConfidence, x.a.Stage.ToString(), x.a.SuggestedStage?.ToString(), x.SuggestedBy, x.a.SuggestedAt,
            x.a.FitScore, x.a.FitRating, x.a.KnockoutFailed, x.Messages))];
    }

    public async Task<List<EmailRow>> EmailsAsync(Guid candidateId, List<Guid>? scope, CancellationToken ct)
    {
        var rows = await VisibleApplications(candidateId, scope).AsNoTracking()
            .Join(db.ApplicationMessages, a => a.Id, m => m.ApplicationId, (a, m) => new { m.MessageId, m.FromCandidate, a.JobId })
            .Join(db.MailMessages, x => x.MessageId, m => m.Id, (x, m) => new { x.MessageId, x.FromCandidate, x.JobId, m.ReceivedAt, m.Subject, m.SourceId })
            .Join(db.MailSources, x => x.SourceId, s => s.Id, (x, s) => new { x.MessageId, x.FromCandidate, x.JobId, x.ReceivedAt, x.Subject, Source = s.Name })
            .GroupJoin(db.Jobs, x => x.JobId, j => j.Id, (x, j) => new { x, j })
            .SelectMany(x => x.j.DefaultIfEmpty(), (x, j) => new { x.x, Code = j == null ? null : j.Code })
            .OrderByDescending(x => x.x.ReceivedAt).ToListAsync(ct);
        // One message can deliver CVs for several jobs: one row per message.
        return [.. rows.GroupBy(r => r.x.MessageId).Select(g => g.First())
            .Select(r => new EmailRow(r.x.MessageId, r.x.ReceivedAt, r.x.Source, r.x.Subject, r.x.FromCandidate, r.Code))];
    }

    /// <summary>Notes, newest first. A HiringManager (<paramref name="ownOnly"/>) sees only their own: staff notes may be about other jobs (ADR 0014).</summary>
    public async Task<List<NoteRow>> NotesAsync(Guid candidateId, Guid userId, bool isAdmin, bool ownOnly, CancellationToken ct) =>
        await db.CandidateNotes.AsNoTracking().Where(n => n.CandidateId == candidateId && (!ownOnly || n.AuthorId == userId)).OrderByDescending(n => n.CreatedAt)
            .Join(db.Users, n => n.AuthorId, u => u.Id, (n, u) => new NoteRow(n.Id, n.AuthorId, u.DisplayName, n.Body, n.CreatedAt, isAdmin || n.AuthorId == userId))
            .ToListAsync(ct);

    public async Task<NoteRow> AddNoteAsync(Guid candidateId, Guid userId, string body, CancellationToken ct)
    {
        var note = new CandidateNote { Id = ids.NewId(), CandidateId = candidateId, AuthorId = userId, Body = body.Trim(), CreatedAt = clock.UtcNow };
        db.CandidateNotes.Add(note);
        audit.Record(AuditActions.CandidateNoteAdded, "candidate", candidateId.ToString(), new { note = note.Id }); // never the text
        await db.SaveChangesAsync(ct);
        var name = await db.Users.Where(u => u.Id == userId).Select(u => u.DisplayName).SingleAsync(ct);
        return new NoteRow(note.Id, userId, name, note.Body, note.CreatedAt, true);
    }

    /// <summary>Authors delete their own notes; Admins any note.</summary>
    public async Task<WorkspaceError> DeleteNoteAsync(Guid candidateId, Guid noteId, Guid userId, bool isAdmin, CancellationToken ct)
    {
        var note = await db.CandidateNotes.SingleOrDefaultAsync(n => n.Id == noteId && n.CandidateId == candidateId, ct);
        if (note is null) return WorkspaceError.NotFound;
        if (!isAdmin && note.AuthorId != userId) return WorkspaceError.Forbidden;
        db.CandidateNotes.Remove(note);
        audit.Record(AuditActions.CandidateNoteDeleted, "candidate", candidateId.ToString(), new { note = noteId, author = note.AuthorId });
        await db.SaveChangesAsync(ct);
        return WorkspaceError.None;
    }

    /// <summary>Audit entries about this candidate and its applications, newest first (staff only).</summary>
    public async Task<List<ActivityRow>> ActivityAsync(Guid candidateId, CancellationToken ct)
    {
        var key = candidateId.ToString();
        var applicationIds = await db.Applications.Where(a => a.CandidateId == candidateId).Select(a => a.Id.ToString()).ToListAsync(ct);
        var orgId = tenant.OrgId;
        return await db.AuditLog.AsNoTracking()
            .Where(e => e.OrgId == orgId) // the audit log is not tenant-filtered (ADR 0002)
            .Where(e => (e.EntityType == "candidate" && e.EntityId == key) || (e.EntityType == "application" && applicationIds.Contains(e.EntityId!)))
            .OrderByDescending(e => e.At).Take(MaxActivity)
            .GroupJoin(db.Users, e => e.UserId, u => u.Id, (e, u) => new { e, u })
            .SelectMany(x => x.u.DefaultIfEmpty(), (x, u) => new ActivityRow(x.e.At, x.e.Action, u == null ? null : u.DisplayName, x.e.EntityType, x.e.DetailsJson))
            .ToListAsync(ct);
    }

    /// <summary>Saves hand edits. A changed header field becomes Manual, so re-extraction keeps it (ADR 0014).</summary>
    public async Task<WorkspaceError> UpdateAsync(Guid candidateId, CandidateEdit edit, CancellationToken ct)
    {
        await using var tx = await LockAsync(ct);
        var c = await db.Candidates.SingleOrDefaultAsync(x => x.Id == candidateId, ct);
        if (c is null) return WorkspaceError.NotFound;
        if (c.MergedIntoId is not null) return WorkspaceError.Conflict;
        var manual = new HashSet<string>(c.ManualFields);
        var changed = new List<string>();
        void Set<T>(string field, T current, T value, Action<T> apply)
        {
            if (EqualityComparer<T>.Default.Equals(current, value)) return;
            apply(value);
            manual.Add(field);
            changed.Add(field);
        }
        Set(ManualField.FullName, c.FullName, Clean(edit.FullName), v => c.FullName = v);
        Set(ManualField.Headline, c.Headline, Clean(edit.Headline), v => c.Headline = v);
        Set(ManualField.Location, (c.LocationCity, c.LocationCountry), (Clean(edit.LocationCity), Clean(edit.LocationCountry)), v => (c.LocationCity, c.LocationCountry) = v);
        Set(ManualField.YearsExperience, c.YearsExperience, edit.YearsExperience is { } y ? decimal.Round(y, 1, MidpointRounding.AwayFromZero) : null, v => c.YearsExperience = v);
        Set(ManualField.EducationLevel, c.HighestEducationLevel, edit.EducationLevel, v => c.HighestEducationLevel = v);
        if (c.Status != edit.Status) { changed.Add("status"); c.Status = edit.Status; }
        var tags = CleanTags(edit.Tags);
        if (!tags.SequenceEqual(c.Tags, StringComparer.Ordinal)) { changed.Add("tags"); c.Tags = tags; }
        if (changed.Count == 0) return WorkspaceError.None;
        c.ManualFields = [.. manual.Order(StringComparer.Ordinal)];
        c.UpdatedAt = clock.UtcNow;
        audit.Record(AuditActions.CandidateUpdated, "candidate", c.Id.ToString(), new { fields = changed, status = c.Status.ToString() }); // names only, no values
        records.Outbox(c.Id, SearchOp.Upsert);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return WorkspaceError.None;
    }

    /// <summary>
    /// Opens a transaction holding the org's candidate lock, which ProfileBuilder and merges also take: a hand edit
    /// and a re-extraction never interleave, so an edit is never overwritten by a profile read before it (ADR 0014).
    /// </summary>
    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> LockAsync(CancellationToken ct)
    {
        var tx = await db.Database.BeginTransactionAsync(ct);
        await locks.LockOrgAsync(ct);
        return tx;
    }

    /// <summary>Returns a field to the AI extraction: it is filled again from the primary CV.</summary>
    public async Task<WorkspaceError> ResetFieldAsync(Guid candidateId, string field, CancellationToken ct)
    {
        await using var tx = await LockAsync(ct);
        var c = await db.Candidates.SingleOrDefaultAsync(x => x.Id == candidateId, ct);
        if (c is null) return WorkspaceError.NotFound;
        if (!c.ManualFields.Contains(field)) return WorkspaceError.None;
        c.ManualFields = [.. c.ManualFields.Where(f => f != field)];
        audit.Record(AuditActions.CandidateUpdated, "candidate", c.Id.ToString(), new { reset = field });
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.CandidateProfile, c.Id, PipelinePriority.Live, ct);
        await tx.CommitAsync(ct);
        return WorkspaceError.None;
    }

    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static string[] CleanTags(IEnumerable<string>? tags) =>
        [.. (tags ?? []).Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(Candidate.MaxTags)];

    public async Task<WorkspaceError> AddSkillAsync(Guid candidateId, string name, CancellationToken ct)
    {
        await using var tx = await LockAsync(ct);
        if (!await db.Candidates.AnyAsync(c => c.Id == candidateId && c.MergedIntoId == null, ct)) return WorkspaceError.NotFound;
        if (SkillCatalog.Clean(name) is not { } clean) return WorkspaceError.Conflict;
        var resolved = await skills.ResolveAsync([clean], ct);
        var skillId = resolved[clean];
        var existing = await db.CandidateSkills.SingleOrDefaultAsync(s => s.CandidateId == candidateId && s.SkillId == skillId, ct);
        if (existing is null) db.CandidateSkills.Add(new CandidateSkill { CandidateId = candidateId, SkillId = skillId, Source = ProfileSource.Manual });
        else existing.Source = ProfileSource.Manual; // confirmed by a person: kept on re-extraction
        audit.Record(AuditActions.CandidateUpdated, "candidate", candidateId.ToString(), new { skillAdded = skillId });
        records.Outbox(candidateId, SearchOp.Upsert);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return WorkspaceError.None;
    }

    /// <summary>Removes a skill added by hand. AI skills come back with the next extraction, so only Manual ones are removed.</summary>
    public async Task<WorkspaceError> RemoveSkillAsync(Guid candidateId, Guid skillId, CancellationToken ct)
    {
        await using var tx = await LockAsync(ct);
        var row = await db.CandidateSkills.SingleOrDefaultAsync(s => s.CandidateId == candidateId && s.SkillId == skillId, ct);
        if (row is null) return WorkspaceError.NotFound;
        if (row.Source != ProfileSource.Manual) return WorkspaceError.Conflict;
        db.CandidateSkills.Remove(row);
        audit.Record(AuditActions.CandidateUpdated, "candidate", candidateId.ToString(), new { skillRemoved = skillId });
        records.Outbox(candidateId, SearchOp.Upsert);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return WorkspaceError.None;
    }

    /// <summary>A Recruiter or Admin moves an application; this also settles a HiringManager's suggestion.</summary>
    public async Task<(WorkspaceError, JobApplication?)> SetStageAsync(Guid applicationId, ApplicationStage stage, CancellationToken ct)
    {
        var app = await db.Applications.SingleOrDefaultAsync(a => a.Id == applicationId, ct);
        if (app is null) return (WorkspaceError.NotFound, null);
        if (app.JobId is null) return (WorkspaceError.Conflict, null); // assign it to a job first
        var from = app.Stage;
        (app.Stage, app.SuggestedStage, app.SuggestedBy, app.SuggestedAt, app.UpdatedAt) = (stage, null, null, null, clock.UtcNow);
        audit.Record(AuditActions.ApplicationStageChanged, "application", app.Id.ToString(), new { from = from.ToString(), to = stage.ToString(), candidate = app.CandidateId });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (WorkspaceError.Conflict, null);
        }
        return (WorkspaceError.None, app);
    }

    /// <summary>A HiringManager suggests a stage for an application to one of their jobs (doc 06 §6).</summary>
    public async Task<WorkspaceError> SuggestStageAsync(Guid applicationId, ApplicationStage stage, Guid userId, List<Guid>? scope, CancellationToken ct)
    {
        var app = await db.Applications.SingleOrDefaultAsync(a => a.Id == applicationId, ct);
        if (app is null || app.JobId is not { } jobId || (scope is not null && !scope.Contains(jobId))) return WorkspaceError.NotFound;
        (app.SuggestedStage, app.SuggestedBy, app.SuggestedAt) = (stage == app.Stage ? null : stage, stage == app.Stage ? null : userId, stage == app.Stage ? null : clock.UtcNow);
        audit.Record(AuditActions.ApplicationStageSuggested, "application", app.Id.ToString(), new { stage = stage.ToString(), candidate = app.CandidateId });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return WorkspaceError.Conflict;
        }
        return WorkspaceError.None;
    }

    /// <summary>
    /// Adds the candidate to a job by hand (attribution Manual) with their primary CV and the latest email that delivered
    /// it. An unassigned application of that CV is assigned instead of creating a second one.
    /// </summary>
    public async Task<(WorkspaceError, Guid?)> AddToJobAsync(Guid candidateId, Guid jobId, CancellationToken ct)
    {
        await using var tx = await LockAsync(ct);
        var c = await db.Candidates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == candidateId && x.MergedIntoId == null, ct);
        if (c is null || !await db.Jobs.AnyAsync(j => j.Id == jobId, ct)) return (WorkspaceError.NotFound, null);
        if (!await AcceptsApplicationsAsync(jobId, ct)) return (WorkspaceError.Conflict, null);
        if (c.PrimaryDocumentId is not { } documentId) return (WorkspaceError.NoDocument, null);
        if (await db.Applications.AnyAsync(a => a.CandidateId == candidateId && a.JobId == jobId && a.DocumentId == documentId, ct))
            return (WorkspaceError.Conflict, null);
        var unassigned = await db.Applications.Where(a => a.CandidateId == candidateId && a.JobId == null && a.DocumentId == documentId).Select(a => a.Id).FirstOrDefaultAsync(ct);
        if (unassigned != Guid.Empty)
        {
            var assigned = await AssignAsync(unassigned, jobId, ct);
            if (assigned.Item1 == WorkspaceError.None) await tx.CommitAsync(ct);
            return (assigned.Item1, assigned.Item2);
        }

        var latest = await db.Applications.AsNoTracking().Where(a => a.CandidateId == candidateId && a.DocumentId == documentId)
            .Join(db.ApplicationMessages, a => a.Id, m => m.ApplicationId, (a, m) => new { m.MessageId, m.FromCandidate })
            .Join(db.MailMessages, x => x.MessageId, m => m.Id, (x, m) => new { x.MessageId, x.FromCandidate, m.SourceId, m.ReceivedAt })
            .OrderByDescending(x => x.ReceivedAt).FirstOrDefaultAsync(ct);
        if (latest is null) return (WorkspaceError.NoDocument, null);
        var now = clock.UtcNow;
        var app = new JobApplication
        {
            Id = ids.NewId(), CandidateId = candidateId, JobId = jobId, DocumentId = documentId, MessageId = latest.MessageId, SourceId = latest.SourceId,
            ReceivedAt = latest.ReceivedAt, Attribution = Attribution.Manual, CreatedAt = now, UpdatedAt = now,
        };
        db.Applications.Add(app);
        db.ApplicationMessages.Add(new ApplicationMessage { ApplicationId = app.Id, MessageId = latest.MessageId, FromCandidate = latest.FromCandidate, CreatedAt = now });
        audit.Record(AuditActions.ApplicationAdded, "application", app.Id.ToString(), new { candidate = candidateId, job = jobId });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            return (WorkspaceError.Conflict, null);
        }
        await FinishAsync(candidateId, app.Id, ct);
        await tx.CommitAsync(ct);
        return (WorkspaceError.None, app.Id);
    }

    /// <summary>
    /// Assigns an unassigned application to a job (doc 03 §6, attribution Manual). When the same CV is already an
    /// application to that job, the two become one, keeping every delivering email (doc 02).
    /// </summary>
    /// <param name="attribution">Manual for a person; Inferred for the backlog AI attribution (with its confidence).</param>
    public async Task<(WorkspaceError, Guid?)> AssignAsync(Guid applicationId, Guid jobId, CancellationToken ct,
        Attribution attribution = Attribution.Manual, float? confidence = null)
    {
        if (!await db.Jobs.AnyAsync(j => j.Id == jobId, ct)) return (WorkspaceError.NotFound, null);
        if (!await AcceptsApplicationsAsync(jobId, ct)) return (WorkspaceError.Conflict, null);
        await using var tx = db.Database.CurrentTransaction is null ? await LockAsync(ct) : null; // AddToJob already holds it
        var app = await db.Applications.SingleOrDefaultAsync(a => a.Id == applicationId, ct);
        if (app is null) return (WorkspaceError.NotFound, null);
        if (app.JobId is not null) return (WorkspaceError.Conflict, null);
        if (await db.Candidates.AnyAsync(c => c.Id == app.CandidateId && c.MergedIntoId != null, ct)) return (WorkspaceError.Conflict, null);
        var now = clock.UtcNow;
        var twin = await db.Applications.SingleOrDefaultAsync(a => a.CandidateId == app.CandidateId && a.JobId == jobId && a.DocumentId == app.DocumentId, ct);
        Guid resultId;
        if (twin is null)
        {
            (app.JobId, app.Attribution, app.AttributionConfidence, app.SuggestedJobId, app.UpdatedAt) = (jobId, attribution, confidence, null, now);
            resultId = app.Id;
        }
        else
        {
            var known = await db.ApplicationMessages.Where(m => m.ApplicationId == twin.Id).Select(m => m.MessageId).ToListAsync(ct);
            foreach (var m in await db.ApplicationMessages.Where(m => m.ApplicationId == app.Id).ToListAsync(ct))
            {
                if (!known.Contains(m.MessageId))
                    db.ApplicationMessages.Add(new ApplicationMessage { ApplicationId = twin.Id, MessageId = m.MessageId, FromCandidate = m.FromCandidate, CreatedAt = m.CreatedAt });
                db.ApplicationMessages.Remove(m);
            }
            if (app.ReceivedAt < twin.ReceivedAt) (twin.ReceivedAt, twin.MessageId, twin.SourceId) = (app.ReceivedAt, app.MessageId, app.SourceId);
            twin.UpdatedAt = now;
            db.Applications.Remove(app);
            resultId = twin.Id;
        }
        audit.Record(attribution == Attribution.Manual ? AuditActions.ApplicationAssigned : AuditActions.ApplicationAttributed, "application", resultId.ToString(),
            new { candidate = app.CandidateId, job = jobId, attribution = attribution.ToString(), combinedFrom = twin is null ? (Guid?)null : app.Id });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException || e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Nothing of the failed attempt may ride along with the caller's next save (bulk loops, review M3).
            db.ChangeTracker.Clear();
            return (WorkspaceError.Conflict, null); // assigned or scored at the same moment: reload and try again
        }
        await FinishAsync(app.CandidateId, resultId, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return (WorkspaceError.None, resultId);
    }

    /// <summary>Archived jobs take no new applications. Drafts, open, closed and legacy jobs do (late CVs, the backlog import).</summary>
    private Task<bool> AcceptsApplicationsAsync(Guid jobId, CancellationToken ct) =>
        db.Jobs.AnyAsync(j => j.Id == jobId && j.Status != JobStatus.Archived, ct);

    private async Task FinishAsync(Guid candidateId, Guid applicationId, CancellationToken ct)
    {
        var candidate = await db.Candidates.SingleAsync(c => c.Id == candidateId, ct);
        await records.RefreshAsync(candidate, ct); // jobs aimed, times received, search document
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.ApplicationScore, applicationId, PipelinePriority.Live, ct);
    }

    public async Task<InboxPage> InboxAsync(InboxFilter filter, int offset, CancellationToken ct,
        InboxSort? sort = null, SortDirection direction = SortDirection.Desc, InboxQuery? narrow = null)
    {
        var query = db.Applications.AsNoTracking().Where(a => a.JobId == null)
            .Join(db.Candidates.Where(c => c.MergedIntoId == null), a => a.CandidateId, c => c.Id, (a, c) => new { a, c })
            .Join(db.MailMessages, x => x.a.MessageId, m => m.Id, (x, m) => new { x.a, x.c, m.Subject, m.IsBacklog, m.FromAddress, m.FromName });
        var all = query;
        // ToLower() becomes SQL lower(): the database compares, so the client's culture plays no part (CA1304/CA1311).
#pragma warning disable CA1304, CA1311
        if (narrow is not null)
        {
            if (narrow.SourceId is { } source) query = query.Where(x => x.a.SourceId == source);
            if (!string.IsNullOrWhiteSpace(narrow.City))
            {
                var city = Search.TextSearch.Like(narrow.City.Trim()); // escaped: a whole-value, case-insensitive match
                query = query.Where(x => x.c.LocationCity != null && EF.Functions.ILike(x.c.LocationCity.Trim(), city, "\\"));
            }
            var tz = TimeSpan.Zero; // dates are UTC days, as the list shows received times
            if (narrow.From is { } from) { var start = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), tz); query = query.Where(x => x.a.ReceivedAt >= start); }
            if (narrow.To is { } to) { var end = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), tz); query = query.Where(x => x.a.ReceivedAt < end); }
            if (!string.IsNullOrWhiteSpace(narrow.Text))
            {
                var pattern = "%" + Search.TextSearch.Like(narrow.Text.Trim()) + "%";
                query = query.Where(x => EF.Functions.ILike(x.c.FullName ?? "", pattern, "\\") || EF.Functions.ILike(x.c.Code, pattern, "\\")
                    || EF.Functions.ILike(x.c.Headline ?? "", pattern, "\\") || EF.Functions.ILike(x.c.LocationCity ?? "", pattern, "\\")
                    || EF.Functions.ILike(x.c.PrimaryEmail ?? "", pattern, "\\")
                    || EF.Functions.ILike(x.Subject ?? "", pattern, "\\") || EF.Functions.ILike(x.FromAddress ?? "", pattern, "\\")
                    || EF.Functions.ILike(x.FromName ?? "", pattern, "\\"));
            }
        }
        query = filter switch
        {
            InboxFilter.Backlog => query.Where(x => x.IsBacklog),
            InboxFilter.Live => query.Where(x => !x.IsBacklog),
            InboxFilter.Suggested => query.Where(x => x.a.SuggestedJobId != null),
            _ => query,
        };
        var total = await query.CountAsync(ct);
        var ordered = (sort ?? (filter == InboxFilter.Suggested ? InboxSort.Confidence : InboxSort.Received)) switch
        {
            InboxSort.Candidate => query.ByPresent(x => x.c.FullName == null, x => x.c.FullName!.ToLower(), direction),
            InboxSort.Subject => query.ByPresent(x => x.Subject == null, x => x.Subject!.ToLower(), direction),
            InboxSort.Confidence => query.ByPresent(x => x.a.SuggestedJobId == null, x => x.a.AttributionConfidence, direction),
            InboxSort.City => query.ByPresent(x => x.c.LocationCity == null, x => x.c.LocationCity!.ToLower(), direction),
            _ => query.By(x => x.a.ReceivedAt, direction),
        };
        // The city filter's choices: every unassigned candidate's city, whatever else is filtered, so the list stays put.
        var cities = await all.Where(x => x.c.LocationCity != null && x.c.LocationCity.Trim() != "")
            .GroupBy(x => x.c.LocationCity!.Trim().ToLower())
            .Select(g => new { Name = g.Min(x => x.c.LocationCity!.Trim())!, Count = g.Count() })
            .OrderByDescending(g => g.Count).ThenBy(g => g.Name).Take(MaxInboxCities).ToListAsync(ct);
#pragma warning restore CA1304, CA1311
        ordered = ordered.ThenByDescending(x => x.a.ReceivedAt).ThenBy(x => x.a.Id);
        var rows = await ordered.Skip(Math.Max(0, offset)).Take(MaxInbox)
            .Join(db.MailSources, x => x.a.SourceId, s => s.Id, (x, s) => new { x.a, x.c, x.Subject, x.IsBacklog, Source = s.Name })
            .GroupJoin(db.Jobs, x => x.a.SuggestedJobId, j => j.Id, (x, j) => new { x, j })
            .SelectMany(y => y.j.DefaultIfEmpty(), (y, j) => new InboxRow(y.x.a.Id, y.x.c.Id, y.x.c.Code, y.x.c.FullName, y.x.c.Headline, y.x.c.LocationCity, y.x.a.ReceivedAt,
                y.x.Source, y.x.Subject, db.ApplicationMessages.Count(m => m.ApplicationId == y.x.a.Id), y.x.IsBacklog,
                y.x.a.SuggestedJobId, j == null ? null : j.Title, y.x.a.SuggestedJobId == null ? null : y.x.a.AttributionConfidence, y.x.a.AttributionReason))
            .ToListAsync(ct);
        var sources = await db.MailSources.AsNoTracking().OrderBy(s => s.Name).Select(s => new InboxSource(s.Id, s.Name)).ToListAsync(ct);
        return new InboxPage(rows, total, sources, cities.Select(c => new InboxCity(c.Name, c.Count)).ToList());
    }

    public const int MaxBulk = 500;
    public const int MaxInboxCities = 200;

    /// <summary>Assigns many unassigned applications to one job (doc 03 §7 bulk actions); each as a person's decision.</summary>
    public async Task<BulkResult> AssignManyAsync(IReadOnlyCollection<Guid> applicationIds, Guid jobId, CancellationToken ct)
    {
        var assigned = 0;
        foreach (var id in applicationIds.Distinct().Take(MaxBulk))
            if ((await AssignAsync(id, jobId, ct)).Item1 == WorkspaceError.None) assigned++;
        return new BulkResult(assigned, applicationIds.Count - assigned);
    }

    /// <summary>Accepts the AI's suggested job for each application that has one: a person confirms, so the attribution is Manual.</summary>
    public async Task<BulkResult> AcceptSuggestionsAsync(IReadOnlyCollection<Guid> applicationIds, CancellationToken ct)
    {
        var ids = applicationIds.Distinct().Take(MaxBulk).ToList();
        var suggested = await db.Applications.AsNoTracking().Where(a => ids.Contains(a.Id) && a.JobId == null && a.SuggestedJobId != null)
            .Select(a => new { a.Id, Job = a.SuggestedJobId!.Value }).ToListAsync(ct);
        var assigned = 0;
        foreach (var s in suggested)
            if ((await AssignAsync(s.Id, s.Job, ct)).Item1 == WorkspaceError.None) assigned++;
        return new BulkResult(assigned, applicationIds.Count - assigned);
    }

    public Task<int> InboxCountAsync(CancellationToken ct) =>
        db.Applications.CountAsync(a => a.JobId == null && db.Candidates.Any(c => c.Id == a.CandidateId && c.MergedIntoId == null), ct);

    public async Task<List<ApplicantRow>> ApplicantsAsync(Guid jobId, CancellationToken ct) =>
        await db.Applications.AsNoTracking().Where(a => a.JobId == jobId)
            .Join(db.Candidates.Where(c => c.MergedIntoId == null), a => a.CandidateId, c => c.Id, (a, c) => new { a, c })
            .OrderByDescending(x => x.a.FitScore.HasValue).ThenByDescending(x => x.a.FitScore).ThenByDescending(x => x.a.ReceivedAt)
            .Take(MaxApplicants)
            .Select(x => new ApplicantRow(x.a.Id, x.c.Id, x.c.Code, x.c.FullName, x.c.Headline, x.c.YearsExperience, x.a.ReceivedAt,
                x.a.Attribution.ToString(), x.a.Stage.ToString(), x.a.SuggestedStage.HasValue ? x.a.SuggestedStage.Value.ToString() : null,
                x.a.FitScore, x.a.FitRating, x.a.KnockoutFailed, x.c.Status.ToString()))
            .ToListAsync(ct);
}
