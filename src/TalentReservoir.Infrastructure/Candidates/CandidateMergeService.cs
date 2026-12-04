using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Candidates;

public enum CandidateEditError { None, NotFound, SameCandidate, AlreadyMerged, OnlyDocument, NotOpen }

/// <summary>
/// The admin tools of doc 03 §5: merge two candidates (soft: the source keeps <c>merged_into_id</c>), split a document
/// off into a new candidate, and dismiss an identity conflict. Every change is audited; nothing is deleted except an
/// application row that became an exact duplicate, whose messages move to the surviving row (doc 02).
/// </summary>
public sealed class CandidateMergeService(
    AppDbContext db, CandidateLocks locks, CandidateRecords records, AuditLog audit, IIdGenerator ids, IClock clock, ITenantContext tenant)
{
    /// <summary>Most restrictive first: a merge never makes a person contactable again (review M3).</summary>
    public static CandidateStatus Stricter(CandidateStatus a, CandidateStatus b) => Rank(a) >= Rank(b) ? a : b;

    private static int Rank(CandidateStatus s) => s switch
    {
        CandidateStatus.Blacklisted => 3,
        CandidateStatus.DoNotContact => 2,
        CandidateStatus.Hired => 1,
        _ => 0,
    };

    /// <summary>How far an application got; a merge keeps the furthest (review M4).</summary>
    public static int StageRank(ApplicationStage s) => s switch
    {
        ApplicationStage.Hired => 6,
        ApplicationStage.Offer => 5,
        ApplicationStage.Interview => 4,
        ApplicationStage.Shortlisted => 3,
        ApplicationStage.Rejected => 2,
        ApplicationStage.Withdrawn => 1,
        _ => 0,
    };

    public static int AttributionRank(Attribution a) => a switch
    {
        Attribution.Manual => 4,
        Attribution.Exact => 3,
        Attribution.Probable => 2,
        Attribution.Inferred => 1,
        _ => 0,
    };

    public async Task<CandidateEditError> MergeAsync(Guid sourceId, Guid targetId, Guid? userId, CancellationToken ct)
    {
        if (sourceId == targetId) return CandidateEditError.SameCandidate;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await locks.LockOrgAsync(ct);
        var source = await db.Candidates.SingleOrDefaultAsync(c => c.Id == sourceId, ct);
        var target = await db.Candidates.SingleOrDefaultAsync(c => c.Id == targetId, ct);
        if (source is null || target is null) return CandidateEditError.NotFound;
        if (source.MergedIntoId is not null || target.MergedIntoId is not null) return CandidateEditError.AlreadyMerged;
        var now = clock.UtcNow;
        // A journal of what moved, in the audit entry, so the merge can be traced and undone by hand (review L7).
        var movedDocuments = await db.CvDocuments.Where(d => d.CandidateId == sourceId).Select(d => d.Id).ToListAsync(ct);
        var movedIdentifiers = await db.CandidateIdentifiers.Where(i => i.CandidateId == sourceId).Select(i => new { Kind = i.Kind.ToString(), i.SourceDocumentId }).ToListAsync(ct);
        var movedApplications = new List<Guid>();
        var combined = new List<object>();
        var (sourceStatus, targetStatus) = (source.Status, target.Status);

        await db.CvDocuments.Where(d => d.CandidateId == sourceId).ExecuteUpdateAsync(u => u.SetProperty(d => d.CandidateId, targetId), ct);
        await db.CandidateIdentifiers.Where(i => i.CandidateId == sourceId).ExecuteUpdateAsync(u => u.SetProperty(i => i.CandidateId, targetId), ct);
        await db.Candidates.Where(c => c.MergedIntoId == sourceId).ExecuteUpdateAsync(u => u.SetProperty(c => c.MergedIntoId, targetId), ct);
        await db.CandidateNotes.Where(n => n.CandidateId == sourceId).ExecuteUpdateAsync(u => u.SetProperty(n => n.CandidateId, targetId), ct);

        var targetApps = await db.Applications.Where(a => a.CandidateId == targetId).ToListAsync(ct);
        foreach (var app in await db.Applications.Where(a => a.CandidateId == sourceId).ToListAsync(ct))
        {
            var twin = targetApps.FirstOrDefault(t => t.JobId == app.JobId && t.DocumentId == app.DocumentId);
            if (twin is null)
            {
                app.CandidateId = targetId;
                app.UpdatedAt = now;
                movedApplications.Add(app.Id);
                continue;
            }
            // Keep how far it got and the most certain job attribution.
            if (StageRank(app.Stage) > StageRank(twin.Stage)) twin.Stage = app.Stage;
            if (AttributionRank(app.Attribution) > AttributionRank(twin.Attribution))
                (twin.Attribution, twin.AttributionConfidence) = (app.Attribution, app.AttributionConfidence);
            combined.Add(new { removed = app.Id, into = twin.Id, stage = app.Stage.ToString(), attribution = app.Attribution.ToString() });
            // Same CV to the same job: one application with every delivering message (doc 02).
            var twinMessages = await db.ApplicationMessages.Where(m => m.ApplicationId == twin.Id).Select(m => m.MessageId).ToListAsync(ct);
            foreach (var m in await db.ApplicationMessages.Where(m => m.ApplicationId == app.Id).ToListAsync(ct))
            {
                if (!twinMessages.Contains(m.MessageId))
                    db.ApplicationMessages.Add(new ApplicationMessage { ApplicationId = twin.Id, MessageId = m.MessageId, FromCandidate = m.FromCandidate, CreatedAt = m.CreatedAt });
                db.ApplicationMessages.Remove(m);
            }
            if (app.ReceivedAt < twin.ReceivedAt) (twin.ReceivedAt, twin.MessageId, twin.SourceId) = (app.ReceivedAt, app.MessageId, app.SourceId);
            twin.UpdatedAt = now;
            db.Applications.Remove(app);
        }

        var targetConflicts = await db.CandidateConflicts.Where(c => c.CandidateAId == targetId || c.CandidateBId == targetId)
            .Select(c => new { c.DocumentId, c.CandidateAId, c.CandidateBId }).ToListAsync(ct);
        foreach (var conflict in await db.CandidateConflicts.Where(c => c.CandidateAId == sourceId || c.CandidateBId == sourceId).ToListAsync(ct))
        {
            var other = conflict.CandidateAId == sourceId ? conflict.CandidateBId : conflict.CandidateAId;
            var (a, b) = conflict.CandidateAId == sourceId ? (targetId, conflict.CandidateBId) : (conflict.CandidateAId, targetId);
            // Between the two merged candidates, or already recorded for the target: resolved by this merge.
            if (other == targetId || targetConflicts.Any(t => t.DocumentId == conflict.DocumentId && t.CandidateAId == a && t.CandidateBId == b))
            {
                if (conflict.Status == ConflictStatus.Open) (conflict.Status, conflict.ResolvedBy, conflict.ResolvedAt) = (ConflictStatus.Merged, userId, now);
                continue;
            }
            (conflict.CandidateAId, conflict.CandidateBId) = (a, b);
        }

        target.Tags = [.. target.Tags.Union(source.Tags, StringComparer.OrdinalIgnoreCase).Take(Candidate.MaxTags)];
        if (!string.IsNullOrWhiteSpace(source.NotesMd))
            target.NotesMd = string.IsNullOrWhiteSpace(target.NotesMd) ? source.NotesMd : target.NotesMd + "\n\n---\n\n" + source.NotesMd;
        target.FullName ??= source.FullName;
        target.Status = Stricter(source.Status, target.Status);
        source.MergedIntoId = targetId;
        source.UpdatedAt = now;
        audit.Record(AuditActions.CandidateMerged, "candidate", sourceId.ToString(), new
        {
            into = targetId, source.Code, targetCode = target.Code,
            sourceStatus = sourceStatus.ToString(), targetStatus = targetStatus.ToString(), status = target.Status.ToString(),
            documents = movedDocuments, applications = movedApplications, combinedApplications = combined, identifiers = movedIdentifiers,
        }, userId);
        await db.SaveChangesAsync(ct);
        await records.RefreshAsync(target, ct);
        await records.RefreshAsync(source, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return CandidateEditError.None;
    }

    /// <summary>Moves one document, its applications and the identifiers found in it to a new candidate.</summary>
    public async Task<(CandidateEditError Error, Guid? CandidateId)> SplitAsync(Guid documentId, Guid? userId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await locks.LockOrgAsync(ct);
        var document = await db.CvDocuments.SingleOrDefaultAsync(d => d.Id == documentId, ct);
        if (document?.CandidateId is not { } fromId) return (CandidateEditError.NotFound, null);
        var from = await db.Candidates.SingleAsync(c => c.Id == fromId, ct);
        if (await db.CvDocuments.CountAsync(d => d.CandidateId == fromId, ct) < 2) return (CandidateEditError.OnlyDocument, null);

        var now = clock.UtcNow;
        var seq = await locks.NextCodeAsync(ct);
        var created = new Candidate
        {
            Id = ids.NewId(), Code = CandidateLocks.CodeFor(seq), CodeSeq = seq, FirstSeenAt = now, LastSeenAt = now, CreatedAt = now, UpdatedAt = now,
        };
        db.Candidates.Add(created);
        await db.SaveChangesAsync(ct);
        document.CandidateId = created.Id;
        await db.Applications.Where(a => a.DocumentId == documentId && a.CandidateId == fromId)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.CandidateId, created.Id).SetProperty(a => a.UpdatedAt, now), ct);
        await db.CandidateIdentifiers.Where(i => i.CandidateId == fromId && i.SourceDocumentId == documentId)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.CandidateId, created.Id), ct);
        // Identifiers of the old candidate that also appear in this document joined two people: an agency address or a
        // shared phone. They are never used for matching again (review H1).
        var json = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        var found = ContactExtractor.Identities(document.TextContent, Domain.Organizations.OrgSettings.FromJson(json).DefaultPhoneRegion);
        var shared = 0;
        foreach (var identifier in await records.OwnersAsync(found, ct))
        {
            if (identifier.CandidateId != fromId || identifier.Shared) continue;
            identifier.Shared = true;
            shared++;
        }
        audit.Record(AuditActions.CandidateSplit, "cv_document", documentId.ToString(), new { from = fromId, to = created.Id, created.Code, sharedIdentifiers = shared }, userId);
        await db.SaveChangesAsync(ct);
        await records.RefreshAsync(created, ct);
        await records.RefreshAsync(from, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (CandidateEditError.None, created.Id);
    }

    public async Task<CandidateEditError> DismissConflictAsync(Guid conflictId, Guid? userId, CancellationToken ct)
    {
        var conflict = await db.CandidateConflicts.SingleOrDefaultAsync(c => c.Id == conflictId, ct);
        if (conflict is null) return CandidateEditError.NotFound;
        if (conflict.Status != ConflictStatus.Open) return CandidateEditError.NotOpen;
        (conflict.Status, conflict.ResolvedBy, conflict.ResolvedAt) = (ConflictStatus.Dismissed, userId, clock.UtcNow);
        audit.Record(AuditActions.CandidateConflictDismissed, "candidate_conflict", conflictId.ToString(), userId: userId);
        await db.SaveChangesAsync(ct);
        return CandidateEditError.None;
    }
}
