using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Candidates;

/// <summary>
/// How an attachment was settled. Supporting: a non-CV document joined the person whose CV came in the same email.
/// Ignored: a non-CV document in an email without a CV. Waiting: other files of the email are not settled yet (ADR 0027).
/// </summary>
public enum ResolvedBy { KnownDocument, NearDuplicate, Identity, SameMessage, NewCandidate, Supporting, Ignored, Waiting }

public sealed record Resolution(Guid? CandidateId, Guid? ApplicationId, ResolvedBy By, bool NewApplication);

/// <summary>
/// Doc 03 §5 steps 3–5 and the application: links an extracted attachment's document to a candidate and records the
/// submission. Steps 1–2 (same file, same text) happen at extraction, so the document is already known then. Runs
/// under a per-org lock, so it is safe to re-run and to run concurrently (rule 10).
/// </summary>
public sealed class CandidateResolver(AppDbContext db, CandidateLocks locks, CandidateRecords records, IIdGenerator ids, IClock clock, ITenantContext tenant)
{
    public async Task<Resolution> ResolveAsync(Attachment attachment, CancellationToken ct)
    {
        if (attachment.DocumentId is not { } documentId) throw new InvalidOperationException("The attachment has no document.");
        var message = await db.MailMessages.AsNoTracking().SingleAsync(m => m.Id == attachment.MessageId, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await locks.LockOrgAsync(ct);
        var document = await db.CvDocuments.SingleAsync(d => d.Id == documentId, ct);
        var (region, ownAddresses) = await OrgContextAsync(ct);
        if (document.DocType != DocumentType.Cv)
        {
            var settled = await NotACvAsync(attachment, document, message, region, ownAddresses, ct);
            if (settled.By != ResolvedBy.Waiting)
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            return settled;
        }
        // The org's own mailboxes (cover letters addressed "To: jobs@…") are never anybody's identity.
        var found = ContactExtractor.Identities(document.TextContent, region)
            .Where(f => f.Kind != IdentifierKind.Email || !ownAddresses.Contains(f.Normalized)).ToList();

        ResolvedBy by;
        Candidate candidate;
        Candidate? disputed = null;
        if (document.CandidateId is { } known)
        {
            candidate = await records.LiveAsync(known, ct);
            by = ResolvedBy.KnownDocument;
        }
        else
        {
            (candidate, by, disputed) = await DecideAsync(document, message, found, ct);
            document.CandidateId = candidate.Id;
            // A name now, before the AI reading (which may never send names to its provider, doc 04 §3.3): the CV's own
            // "Name:" line or top line, else the sender's display name when the email came from the CV's own address.
            candidate.FullName ??= NameOf(document.TextContent) ?? SenderName(message, found);
        }

        var others = await records.ClaimIdentifiersAsync(candidate.Id, document.Id, found, ct);
        await FlagConflictsAsync(document, candidate, others, found, ct);
        if (disputed is not null) await AddConflictAsync(document, candidate.Id, disputed.Id, by == ResolvedBy.NewCandidate ? "EmailVsSimilarText" : by.ToString(), ct);

        var (application, isNew) = await ApplicationAsync(candidate, document, message, ct);
        attachment.Status = AttachmentStatus.Resolved;
        attachment.Error = null;
        attachment.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        await records.RefreshAsync(candidate, ct);
        if (disputed is not null) await records.RefreshAsync(disputed, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new Resolution(candidate.Id, application.Id, by, isNew);
    }

    /// <summary>
    /// Doc 03 §5 steps 3–5. A match is not taken when the document carries its own, unowned email and the matched
    /// candidate already has different ones: that is a different person using a shared identifier (an agency phone)
    /// or someone else's CV. A new candidate is created and the match recorded as a conflict (review H1).
    /// </summary>
    private async Task<(Candidate Chosen, ResolvedBy By, Candidate? Disputed)> DecideAsync(
        CvDocument document, MailMessage message, IReadOnlyList<FoundContact> found, CancellationToken ct)
    {
        var owners = await records.OwnersAsync(found, ct);
        var ownEmails = found.Where(f => f.Kind == IdentifierKind.Email && !owners.Any(o => o.Kind == IdentifierKind.Email && o.ValueNormalized == f.Normalized))
            .Select(f => f.Normalized).ToList();

        // 3. Near-duplicate text: same person, new version.
        if (await records.NearDuplicateAsync(document, ct) is { CandidateId: { } nearId })
        {
            var near = await records.LiveAsync(nearId, ct);
            if (!await ContradictsAsync(near, ownEmails, found, ct)) return (near, ResolvedBy.NearDuplicate, null);
            return (await NewCandidateAsync(message, ct), ResolvedBy.NewCandidate, near);
        }

        // 4. Identity: the strongest identifier wins; disagreements become conflicts (flagged after the claim).
        var strongest = owners.Where(o => !o.Shared).OrderBy(o => ContactExtractor.Strength(o.Kind)).FirstOrDefault();
        if (strongest is not null)
        {
            var owner = await records.LiveAsync(strongest.CandidateId, ct);
            if (!await ContradictsAsync(owner, ownEmails, found, ct)) return (owner, ResolvedBy.Identity, null);
            return (await NewCandidateAsync(message, ct), ResolvedBy.NewCandidate, null); // the identifier claim flags the conflict
        }

        // Several CVs in one email are several people (an agency bundle); letters and certificates are not CVs and join
        // the CV's person in NotACvAsync (ADR 0027, replacing the "at most 2 attachments" rule of ADR 0011).

        // 5. A new candidate.
        return (await NewCandidateAsync(message, ct), ResolvedBy.NewCandidate, null);
    }

    /// <summary>
    /// A supporting or business document (ADR 0027). With exactly one CV person in the email it joins that person as an
    /// "other document": no identifiers are claimed (a recommendation letter carries the referee's contacts), no
    /// application is made, and it never becomes the primary CV. With several CV people, the one its contacts point to;
    /// with none (a quotation sent to info@), it is ignored. While another file of the email is still on its way, it waits.
    /// </summary>
    private async Task<Resolution> NotACvAsync(Attachment attachment, CvDocument document, MailMessage message, string? region,
        HashSet<string> ownAddresses, CancellationToken ct)
    {
        if (document.CandidateId is { } known) // the same file came before and was placed then
            return Settle(attachment, (await records.LiveAsync(known, ct)).Id, ResolvedBy.KnownDocument);

        var siblings = await db.Attachments.AsNoTracking().Where(a => a.MessageId == message.Id && a.Id != attachment.Id)
            .GroupJoin(db.CvDocuments.AsNoTracking(), a => a.DocumentId, d => d.Id, (a, d) => new { a, d })
            .SelectMany(x => x.d.DefaultIfEmpty(), (x, d) => new
            {
                x.a.Status, DocumentId = d == null ? (Guid?)null : d.Id, Type = d == null ? (DocumentType?)null : d.DocType, CandidateId = d == null ? null : d.CandidateId,
            })
            .ToListAsync(ct);
        var cvPeople = new List<Guid>();
        foreach (var id in siblings.Where(s => s.Status == AttachmentStatus.Resolved && s.Type == DocumentType.Cv && s.CandidateId != null).Select(s => s.CandidateId!.Value).Distinct())
        {
            var live = (await records.LiveAsync(id, ct)).Id;
            if (!cvPeople.Contains(live)) cvPeople.Add(live);
        }
        var unsettled = siblings.Any(s => s.Status is AttachmentStatus.Pending or AttachmentStatus.Downloaded or AttachmentStatus.Scanned
                                          || (s.Status == AttachmentStatus.Extracted && s.Type is DocumentType.Unclassified or DocumentType.Cv));
        if (cvPeople.Count == 0 && unsettled) return new Resolution(null, null, ResolvedBy.Waiting, false);

        var person = cvPeople.Count == 1 ? cvPeople[0] : (Guid?)null;
        if (cvPeople.Count > 1)
        {
            // Several CVs: the one person this document's contacts belong to, else nobody.
            var found = ContactExtractor.Identities(document.TextContent, region)
                .Where(f => f.Kind != IdentifierKind.Email || !ownAddresses.Contains(f.Normalized)).ToList();
            var owners = (await records.OwnersAsync(found, ct)).Where(o => !o.Shared).Select(o => o.CandidateId).Distinct().ToList();
            var matches = cvPeople.Where(owners.Contains).ToList();
            person = matches.Count == 1 ? matches[0] : null;
        }
        if (person is { } chosen)
        {
            // A CV under an open identity conflict may be someone using another person's contacts: its letters and
            // certificates are not slipped onto that person; an Admin places them again once the conflict is settled (review M4).
            var cvDocuments = siblings.Where(s => s.Type == DocumentType.Cv && s.DocumentId != null).Select(s => s.DocumentId!.Value).ToList();
            if (await db.CandidateConflicts.AsNoTracking().AnyAsync(c => cvDocuments.Contains(c.DocumentId) && c.Status == ConflictStatus.Open, ct))
                return Ignore(attachment, RejectReasons.CvDisputed);
            document.CandidateId = chosen;
            return Settle(attachment, chosen, ResolvedBy.Supporting);
        }
        return Ignore(attachment, RejectReasons.NotCv);
    }

    private Resolution Ignore(Attachment attachment, string reason)
    {
        attachment.Status = AttachmentStatus.Ignored;
        attachment.RejectReason = reason;
        attachment.Error = null;
        attachment.UpdatedAt = clock.UtcNow;
        return new Resolution(null, null, ResolvedBy.Ignored, false);
    }

    private Resolution Settle(Attachment attachment, Guid candidateId, ResolvedBy by)
    {
        attachment.Status = AttachmentStatus.Resolved;
        attachment.Error = null;
        attachment.UpdatedAt = clock.UtcNow;
        return new Resolution(candidateId, null, by, false);
    }

    /// <summary>The document has an email nobody owns, the candidate has emails, and the document shows none of them.</summary>
    private async Task<bool> ContradictsAsync(Candidate candidate, List<string> ownEmails, IReadOnlyList<FoundContact> found, CancellationToken ct)
    {
        if (ownEmails.Count == 0) return false;
        var emails = await db.CandidateIdentifiers.Where(i => i.CandidateId == candidate.Id && i.Kind == IdentifierKind.Email)
            .Select(i => i.ValueNormalized).ToListAsync(ct);
        return emails.Count > 0 && !found.Any(f => f.Kind == IdentifierKind.Email && emails.Contains(f.Normalized));
    }

    /// <summary>A name rule that runs too long gives no name rather than failing the CV (review L5).</summary>
    private static string? NameOf(string text)
    {
        try { return NameHeuristic.Guess(text); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static string? SenderName(MailMessage message, IReadOnlyList<FoundContact> found)
    {
        if (string.IsNullOrWhiteSpace(message.FromAddress)) return null;
        var from = ContactExtractor.Identities(message.FromAddress, null).FirstOrDefault(f => f.Kind == IdentifierKind.Email)?.Normalized;
        return from is not null && found.Any(f => f.Kind == IdentifierKind.Email && f.Normalized == from) ? NameHeuristic.AsName(message.FromName) : null;
    }

    private async Task<Candidate> NewCandidateAsync(MailMessage message, CancellationToken ct)
    {
        var seq = await locks.NextCodeAsync(ct);
        var now = clock.UtcNow;
        var candidate = new Candidate
        {
            Id = ids.NewId(), Code = CandidateLocks.CodeFor(seq), CodeSeq = seq,
            FirstSeenAt = message.ReceivedAt, LastSeenAt = message.ReceivedAt, CreatedAt = now, UpdatedAt = now,
        };
        db.Candidates.Add(candidate);
        await db.SaveChangesAsync(ct);
        return candidate;
    }

    private async Task FlagConflictsAsync(CvDocument document, Candidate chosen, List<CandidateIdentifier> others, IReadOnlyList<FoundContact> found, CancellationToken ct)
    {
        var chosenKinds = await db.CandidateIdentifiers.Where(i => i.CandidateId == chosen.Id).Select(i => new { i.Kind, i.ValueNormalized }).ToListAsync(ct);
        chosenKinds.AddRange(db.CandidateIdentifiers.Local.Where(i => i.CandidateId == chosen.Id).Select(i => new { i.Kind, i.ValueNormalized }));
        foreach (var group in others.GroupBy(o => o.CandidateId))
        {
            var other = await records.LiveAsync(group.Key, ct);
            if (other.Id == chosen.Id) continue;
            var otherKind = group.OrderBy(o => ContactExtractor.Strength(o.Kind)).First().Kind;
            var chosenKind = found.Where(f => chosenKinds.Any(c => c.Kind == f.Kind && c.ValueNormalized == f.Normalized))
                .Select(f => (IdentifierKind?)f.Kind).OrderBy(k => ContactExtractor.Strength(k!.Value)).FirstOrDefault();
            await AddConflictAsync(document, chosen.Id, other.Id, chosenKind is { } k ? $"{k}Vs{otherKind}" : $"SimilarTextVs{otherKind}", ct);
        }
    }

    private async Task AddConflictAsync(CvDocument document, Guid chosenId, Guid otherId, string reason, CancellationToken ct)
    {
        if (chosenId == otherId) return;
        var exists = db.CandidateConflicts.Local.Any(c => c.DocumentId == document.Id && c.CandidateAId == chosenId && c.CandidateBId == otherId)
                     || await db.CandidateConflicts.AnyAsync(c => c.DocumentId == document.Id && c.CandidateAId == chosenId && c.CandidateBId == otherId, ct);
        if (exists) return;
        db.CandidateConflicts.Add(new CandidateConflict
        {
            Id = ids.NewId(), DocumentId = document.Id, CandidateAId = chosenId, CandidateBId = otherId, Reason = reason, CreatedAt = clock.UtcNow,
        });
    }

    private async Task<(JobApplication, bool)> ApplicationAsync(Candidate candidate, CvDocument document, MailMessage message, CancellationToken ct)
    {
        var jobId = message.JobId;
        var application = await db.Applications.SingleOrDefaultAsync(
            a => a.CandidateId == candidate.Id && a.JobId == jobId && a.DocumentId == document.Id, ct);
        var now = clock.UtcNow;
        var isNew = application is null;
        if (application is null)
        {
            application = new JobApplication
            {
                Id = ids.NewId(), CandidateId = candidate.Id, JobId = jobId, DocumentId = document.Id, MessageId = message.Id,
                SourceId = message.SourceId, ReceivedAt = message.ReceivedAt, Attribution = JobApplication.FromMatch(jobId is null ? Domain.Jobs.JobMatch.None : message.JobMatch),
                CreatedAt = now, UpdatedAt = now,
            };
            db.Applications.Add(application);
        }
        else if (message.ReceivedAt < application.ReceivedAt)
        {
            // An older copy arrived later (backlog): the application dates from the first delivery.
            application.ReceivedAt = message.ReceivedAt;
            application.MessageId = message.Id;
            application.SourceId = message.SourceId;
            application.UpdatedAt = now;
        }
        var appId = application.Id;
        if (!await db.ApplicationMessages.AnyAsync(m => m.ApplicationId == appId && m.MessageId == message.Id, ct)
            && !db.ApplicationMessages.Local.Any(m => m.ApplicationId == appId && m.MessageId == message.Id))
        {
            // Who delivered it: the candidate, or a third party (review M5).
            var sender = IdentityNormalizer.Email(message.FromAddress);
            var fromCandidate = sender is not null
                && (db.CandidateIdentifiers.Local.Any(i => i.CandidateId == candidate.Id && i.Kind == IdentifierKind.Email && i.ValueNormalized == sender)
                    || await db.CandidateIdentifiers.AnyAsync(i => i.CandidateId == candidate.Id && i.Kind == IdentifierKind.Email && i.ValueNormalized == sender, ct));
            db.ApplicationMessages.Add(new ApplicationMessage { ApplicationId = appId, MessageId = message.Id, FromCandidate = fromCandidate, CreatedAt = now });
        }
        return (application, isNew);
    }

    private async Task<(string? Region, HashSet<string> OwnAddresses)> OrgContextAsync(CancellationToken ct)
    {
        var json = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        var settings = OrgSettings.FromJson(json);
        var addresses = await db.MailSources.AsNoTracking().Select(s => s.Address).ToListAsync(ct);
        // Companies publish their own careers addresses on their posts (ADR 0026): applicants quote them too.
        var companies = await db.Companies.AsNoTracking().Select(c => c.SettingsJson).ToListAsync(ct);
        var own = addresses.Append(settings.CareersEmail).Concat(companies.Select(j => CompanySettings.FromJson(j).CareersEmail)).Select(IdentityNormalizer.Email).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return (settings.DefaultPhoneRegion, own);
    }
}
