using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Candidates;

public enum ResolvedBy { KnownDocument, NearDuplicate, Identity, SameMessage, NewCandidate }

public sealed record Resolution(Guid CandidateId, Guid ApplicationId, ResolvedBy By, bool NewApplication);

/// <summary>
/// Doc 03 §5 steps 3–5 and the application: links an extracted attachment's document to a candidate and records the
/// submission. Steps 1–2 (same file, same text) happen at extraction, so the document is already known then. Runs
/// under a per-org lock, so it is safe to re-run and to run concurrently (rule 10).
/// </summary>
public sealed class CandidateResolver(AppDbContext db, CandidateLocks locks, CandidateRecords records, IIdGenerator ids, IClock clock, ITenantContext tenant)
{
    /// <summary>Most attachments one applicant sends together: a CV and a cover letter (ADR 0011).</summary>
    public const int MaxSameMessageAttachments = 2;

    public async Task<Resolution> ResolveAsync(Attachment attachment, CancellationToken ct)
    {
        if (attachment.DocumentId is not { } documentId) throw new InvalidOperationException("The attachment has no document.");
        var message = await db.MailMessages.AsNoTracking().SingleAsync(m => m.Id == attachment.MessageId, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await locks.LockOrgAsync(ct);
        var document = await db.CvDocuments.SingleAsync(d => d.Id == documentId, ct);
        var (region, ownAddresses) = await OrgContextAsync(ct);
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

        // A CV and a cover letter in one email belong to one person; a bundle of several CVs does not (review H2).
        var attachments = await db.Attachments.AsNoTracking()
            .CountAsync(a => a.MessageId == message.Id && a.DocumentId != null, ct);
        if (attachments <= MaxSameMessageAttachments)
        {
            var sibling = await db.Attachments.AsNoTracking()
                .Where(a => a.MessageId == message.Id && a.Status == AttachmentStatus.Resolved && a.DocumentId != null && a.DocumentId != document.Id)
                .Join(db.CvDocuments.AsNoTracking(), a => a.DocumentId, d => d.Id, (a, d) => d.CandidateId)
                .FirstOrDefaultAsync(c => c != null, ct);
            if (sibling is { } siblingId)
            {
                var same = await records.LiveAsync(siblingId, ct);
                if (!await ContradictsAsync(same, ownEmails, found, ct)) return (same, ResolvedBy.SameMessage, null);
                return (await NewCandidateAsync(message, ct), ResolvedBy.NewCandidate, null);
            }
        }

        // 5. A new candidate.
        return (await NewCandidateAsync(message, ct), ResolvedBy.NewCandidate, null);
    }

    /// <summary>The document has an email nobody owns, the candidate has emails, and the document shows none of them.</summary>
    private async Task<bool> ContradictsAsync(Candidate candidate, List<string> ownEmails, IReadOnlyList<FoundContact> found, CancellationToken ct)
    {
        if (ownEmails.Count == 0) return false;
        var emails = await db.CandidateIdentifiers.Where(i => i.CandidateId == candidate.Id && i.Kind == IdentifierKind.Email)
            .Select(i => i.ValueNormalized).ToListAsync(ct);
        return emails.Count > 0 && !found.Any(f => f.Kind == IdentifierKind.Email && emails.Contains(f.Normalized));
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
