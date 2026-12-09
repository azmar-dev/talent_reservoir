using TalentReservoir.Domain.Mail;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Candidates;

public enum EraseError { None, NotFound, Merged }

/// <summary>Why a candidate was erased: a fixed list, so the audit log never holds free text about a person.</summary>
/// <remarks><see cref="SecurityRisk"/> also blocks the senders of the erased emails (ADR 0028).</remarks>
public enum EraseReason { CandidateRequest, NoLongerNeeded, ReceivedInError, Other, SecurityRisk }

/// <summary>
/// "Erase candidate" (doc 06 §8, rule 13): the only hard delete of candidate data. In one transaction it removes the
/// candidate and any duplicates merged into it, with documents, extracted text, profile, applications, notes,
/// identifiers, conflicts, queued work and AI batch items, the emails that carried only this person's CVs, and the
/// stored-file rows no one else uses; the search entry goes through the outbox. File bytes are deleted by the Worker
/// (<see cref="ErasureFilesStage"/>), which also writes the erasure journal kept outside the database.
/// What was removed is recorded in erasure_log as IDs and hashes only, so it can be re-applied after a restore.
/// </summary>
public sealed class CandidateEraser(
    AppDbContext db, CandidateLocks locks, AuditLog audit, IIdGenerator ids, IClock clock, PipelineScheduler scheduler)
{
    /// <param name="block">With <see cref="EraseReason.SecurityRisk"/>: the sender addresses the Admin chose to block (ADR 0028).</param>
    public async Task<(EraseError Error, ErasureEntry? Entry, int BlockedSenders)> EraseAsync(Guid candidateId, EraseReason reason, Guid? userId, CancellationToken ct,
        IReadOnlyCollection<string>? block = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await locks.LockOrgAsync(ct); // candidate resolution and merges take the same lock
        var candidate = await db.Candidates.AsNoTracking().Where(c => c.Id == candidateId)
            .Select(c => new { c.Id, c.MergedIntoId }).SingleOrDefaultAsync(ct);
        if (candidate is null) return (EraseError.NotFound, null, 0);
        if (candidate.MergedIntoId is not null) return (EraseError.Merged, null, 0);

        // Merges re-point to the surviving candidate, so one level holds every duplicate (CandidateMergeService).
        var group = await db.Candidates.AsNoTracking().Where(c => c.Id == candidateId || c.MergedIntoId == candidateId)
            .OrderBy(c => c.Id == candidateId ? 0 : 1).Select(c => new { c.Id, c.Code }).ToListAsync(ct);
        var entry = new ErasureEntry
        {
            Id = ids.NewId(),
            CandidateIds = [.. group.Select(c => c.Id)],
            CandidateCodes = [.. group.Select(c => c.Code)],
            ErasedAt = clock.UtcNow,
            ErasedBy = userId,
        };
        var blocked = reason == EraseReason.SecurityRisk && block is { Count: > 0 } ? await BlockSendersAsync(entry.CandidateIds, group[0].Code, block, userId, ct) : 0;
        var removed = await RemoveAsync(entry, ct);
        db.ErasureLog.Add(entry);
        await scheduler.EnqueueAsync(PipelineKinds.ErasureFiles, entry.Id, PipelinePriority.Live, ct);
        // IDs, codes and counts only (rule 9): the codes identify nobody outside this database.
        audit.Record(AuditActions.CandidateErased, "candidate", candidateId.ToString(), new
        {
            erasure = entry.Id, codes = entry.CandidateCodes, reason = reason.ToString(),
            removed.Documents, removed.Applications, Messages = entry.MessageIds.Length, Files = entry.FileSha256s.Length, BlockedSenders = blocked,
        }, userId);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (EraseError.None, entry, blocked);
    }

    /// <summary>
    /// Re-applies an erasure after a restore (the <c>apply-erasures</c> command): removes whatever of it came back,
    /// records it again if the restored log is older, and queues the byte deletion. Safe to run any number of times.
    /// </summary>
    /// <returns>True when something had come back.</returns>
    public async Task<bool> ReapplyAsync(ErasureEntry known, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await locks.LockOrgAsync(ct);
        var entry = await db.ErasureLog.SingleOrDefaultAsync(e => e.Id == known.Id, ct);
        var missingFromLog = entry is null;
        entry ??= new ErasureEntry
        {
            Id = known.Id,
            CandidateIds = known.CandidateIds,
            CandidateCodes = known.CandidateCodes,
            ErasedAt = known.ErasedAt,
            ErasedBy = known.ErasedBy,
        };
        entry.FileSha256s = Union(entry.FileSha256s, known.FileSha256s);
        entry.MessageIds = [.. entry.MessageIds.Union(known.MessageIds)];
        entry.MessageKeys = Union(entry.MessageKeys, known.MessageKeys);
        var removed = await RemoveAsync(entry, ct);
        var cameBack = missingFromLog || removed.Any;
        if (missingFromLog) db.ErasureLog.Add(entry);
        // Restored buckets can hold the bytes again: always queue the (idempotent) byte deletion.
        entry.FilesDeletedAt = null;
        await scheduler.EnqueueAsync(PipelineKinds.ErasureFiles, entry.Id, PipelinePriority.Live, ct);
        if (cameBack)
            audit.Record(AuditActions.ErasureReapplied, "erasure", entry.Id.ToString(),
                new { codes = entry.CandidateCodes, missingFromLog, removed.Candidates, removed.Documents, removed.Applications });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return cameBack;
    }

    public sealed record Removed(int Candidates, int Documents, int Applications, int Messages, int Files)
    {
        public bool Any => Candidates + Documents + Applications + Messages + Files > 0;
    }

    /// <summary>
    /// The addresses a security-risk erase of these candidates could block (ADR 0028): the senders of their emails,
    /// first email of each with its subject and date, and the candidates' own file names in it. Addresses at the
    /// domains of the org's own mailboxes are never offered (colleagues forwarding CVs, aliases).
    /// </summary>
    public async Task<List<SenderCandidate>> SendersAsync(IReadOnlyCollection<Guid> candidateIds, CancellationToken ct)
    {
        var cids = await db.Candidates.AsNoTracking().Where(c => candidateIds.Contains(c.Id) || (c.MergedIntoId != null && candidateIds.Contains(c.MergedIntoId.Value)))
            .Select(c => c.Id).ToListAsync(ct);
        var docIds = await db.CvDocuments.AsNoTracking().Where(d => d.CandidateId != null && cids.Contains(d.CandidateId.Value)).Select(d => d.Id).ToListAsync(ct);
        var appIds = db.Applications.Where(a => cids.Contains(a.CandidateId)).Select(a => a.Id);
        var messageIds = await db.Applications.Where(a => cids.Contains(a.CandidateId)).Select(a => a.MessageId)
            .Concat(db.ApplicationMessages.Where(m => appIds.Contains(m.ApplicationId)).Select(m => m.MessageId))
            .Concat(db.Attachments.Where(a => a.DocumentId != null && docIds.Contains(a.DocumentId.Value)).Select(a => a.MessageId))
            .Distinct().ToListAsync(ct);
        var messages = await db.MailMessages.AsNoTracking().Where(m => messageIds.Contains(m.Id) && m.FromAddress != null)
            .OrderBy(m => m.ReceivedAt).Select(m => new { m.Id, m.FromAddress, m.Subject, m.ReceivedAt }).ToListAsync(ct);
        var ownDomains = (await db.MailSources.AsNoTracking().Select(s => s.Address).ToListAsync(ct))
            .Select(a => BlockedSender.Normalize(a).Split('@').Last()).Where(d => d.Length > 0).ToHashSet();
        var result = new List<SenderCandidate>();
        foreach (var first in messages.GroupBy(m => BlockedSender.Normalize(m.FromAddress!)).Select(g => g.First()))
        {
            var address = BlockedSender.Normalize(first.FromAddress!);
            if (!address.Contains('@') || ownDomains.Contains(address.Split('@').Last())) continue;
            // Only this person's own files: an agency email may carry other people's CVs too (review M1).
            var files = await db.Attachments.AsNoTracking().Where(a => a.MessageId == first.Id && a.DocumentId != null && docIds.Contains(a.DocumentId.Value))
                .OrderBy(a => a.CreatedAt).Select(a => a.FileName ?? "").Take(BlockedSender.MaxFiles).ToListAsync(ct);
            result.Add(new SenderCandidate(address, first.Subject, first.ReceivedAt, [.. files.Where(f => f.Length > 0)]));
        }
        return result;
    }

    public sealed record SenderCandidate(string Address, string? Subject, DateTimeOffset ReceivedAt, string[] Files);

    /// <summary>
    /// Blocks the chosen senders among <see cref="SendersAsync"/> (an address not offered there is ignored), and stops
    /// the email from them still on its way through the pipeline (review M3). Returns how many were newly blocked.
    /// </summary>
    private async Task<int> BlockSendersAsync(Guid[] candidateIds, string code, IReadOnlyCollection<string> chosen, Guid? userId, CancellationToken ct)
    {
        var wanted = chosen.Select(BlockedSender.Normalize).ToHashSet();
        var offered = (await SendersAsync(candidateIds, ct)).Where(s => wanted.Contains(s.Address)).ToList();
        var already = (await db.BlockedSenders.AsNoTracking().Select(b => b.Address).ToListAsync(ct)).ToHashSet();
        var added = new List<string>();
        foreach (var s in offered)
        {
            if (!already.Add(s.Address)) continue;
            var block = new BlockedSender
            {
                Id = ids.NewId(), Address = s.Address, CauseSubject = s.Subject, CauseReceivedAt = s.ReceivedAt, CauseFiles = s.Files,
                CauseCandidateCode = code, BlockedAt = clock.UtcNow, BlockedBy = userId,
            };
            db.BlockedSenders.Add(block);
            audit.Record(AuditActions.SenderBlocked, "blocked_sender", block.Id.ToString(), new { candidate = code }, userId); // no address in the audit log
            added.Add(s.Address);
        }
        if (added.Count == 0) return 0;
        // Their other emails already stored but not finished: set aside, and their queued work dropped.
#pragma warning disable CA1304, CA1311 // runs in SQL as lower(); EF cannot translate ToLowerInvariant
        var messages = db.MailMessages.Where(m => m.FromAddress != null && added.Contains(m.FromAddress.ToLower())).Select(m => m.Id);
#pragma warning restore CA1304, CA1311
        var open = await db.Attachments.Where(a => messages.Contains(a.MessageId)
                && (a.Status == AttachmentStatus.Pending || a.Status == AttachmentStatus.Downloaded || a.Status == AttachmentStatus.Scanned || a.Status == AttachmentStatus.Extracted))
            .Select(a => a.Id).ToListAsync(ct);
        await db.Attachments.Where(a => open.Contains(a.Id)).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.Status, AttachmentStatus.Ignored).SetProperty(a => a.RejectReason, RejectReasons.BlockedSender)
            .SetProperty(a => a.UpdatedAt, clock.UtcNow), ct);
        var messageIds = await messages.ToListAsync(ct);
        var entities = open.Concat(messageIds).ToList();
        await db.PipelineJobs.Where(j => entities.Contains(j.EntityId) && j.Status == PipelineJobStatus.Pending).ExecuteDeleteAsync(ct);
        return added.Count;
    }

    /// <summary>
    /// Deletes everything reachable from the entry's candidates, emails and files, and fills the entry with what it
    /// found (file hashes, emails and their keys). Runs inside the caller's transaction, under the org lock.
    /// </summary>
    private async Task<Removed> RemoveAsync(ErasureEntry entry, CancellationToken ct)
    {
        var cids = entry.CandidateIds.ToList();
        var candidates = await db.Candidates.CountAsync(c => cids.Contains(c.Id), ct);
        var docs = await db.CvDocuments.Where(d => d.CandidateId != null && cids.Contains(d.CandidateId.Value))
            .Select(d => new { d.Id, d.FileSha256, d.SanitizedPdfSha256 }).ToListAsync(ct);
        var docIds = docs.Select(d => d.Id).ToList();
        var shas = new HashSet<byte[]>(entry.FileSha256s, ByteArrayComparer.Instance);
        foreach (var d in docs) { shas.Add(d.FileSha256); shas.Add(d.SanitizedPdfSha256); }
        shas.UnionWith(await db.CvDocumentFiles.Where(f => docIds.Contains(f.DocumentId)).Select(f => f.FileSha256).ToListAsync(ct));
        var appIds = await db.Applications.Where(a => cids.Contains(a.CandidateId)).Select(a => a.Id).ToListAsync(ct);

        // Emails that delivered these CVs. One that also carried someone else's CV (an agency sending several) stays;
        // only this person's attachments are taken out of it.
        var shaList = shas.ToList();
        // A file hash alone links an attachment to this person only for emails that arrived before the erasure; the
        // same file sent again later is a new submission and is kept (on a re-apply after a restore, too).
        var erasedAt = entry.ErasedAt;
        var touched = new HashSet<Guid>(entry.MessageIds);
        touched.UnionWith(await db.ApplicationMessages.Where(m => appIds.Contains(m.ApplicationId)).Select(m => m.MessageId).ToListAsync(ct));
        touched.UnionWith(await db.Applications.Where(a => appIds.Contains(a.Id)).Select(a => a.MessageId).ToListAsync(ct));
        touched.UnionWith(await db.Attachments.Where(a => (a.DocumentId != null && docIds.Contains(a.DocumentId.Value))
                || (a.FileSha256 != null && shaList.Contains(a.FileSha256) && db.MailMessages.Any(m => m.Id == a.MessageId && m.ReceivedAt <= erasedAt)))
            .Select(a => a.MessageId).ToListAsync(ct));
        var touchedList = touched.ToList();
        var shared = new HashSet<Guid>(await db.Attachments
            .Where(a => touchedList.Contains(a.MessageId) && a.DocumentId != null && !docIds.Contains(a.DocumentId.Value))
            .Select(a => a.MessageId).ToListAsync(ct));
        shared.UnionWith(await db.Applications.Where(a => touchedList.Contains(a.MessageId) && !cids.Contains(a.CandidateId))
            .Select(a => a.MessageId).ToListAsync(ct));
        shared.UnionWith(await db.ApplicationMessages.Where(m => touchedList.Contains(m.MessageId))
            .Join(db.Applications, m => m.ApplicationId, a => a.Id, (m, a) => new { m.MessageId, a.CandidateId })
            .Where(x => !cids.Contains(x.CandidateId)).Select(x => x.MessageId).ToListAsync(ct));
        var erasedMessages = touched.Where(m => !shared.Contains(m)).ToList();
        // The same email stored again from another mailbox (doc 03 §1.4) goes with it.
        erasedMessages.AddRange(await db.MailMessages.Where(m => m.DuplicateOfId != null && erasedMessages.Contains(m.DuplicateOfId.Value)
            && !erasedMessages.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct));
        var present = await db.MailMessages.Where(m => erasedMessages.Contains(m.Id))
            .Select(m => new { m.Id, m.SourceId, m.ProviderMessageId, m.InternetMessageId, m.FromAddress }).ToListAsync(ct);
        // Rejected or infected attachments of those emails were this person's files too.
        shas.UnionWith(await db.Attachments.Where(a => erasedMessages.Contains(a.MessageId) && a.FileSha256 != null)
            .Select(a => a.FileSha256!).ToListAsync(ct));
        shaList = [.. shas];
        var attachmentIds = await db.Attachments.Where(a => erasedMessages.Contains(a.MessageId)
                || (a.DocumentId != null && docIds.Contains(a.DocumentId.Value))
                || (a.FileSha256 != null && shaList.Contains(a.FileSha256) && db.MailMessages.Any(m => m.Id == a.MessageId && m.ReceivedAt <= erasedAt)))
            .Select(a => a.Id).ToListAsync(ct);

        // Queued work and AI batch items about any of it (a batch request holds CV text).
        var entities = cids.Concat(docIds).Concat(appIds).Concat(erasedMessages).Concat(attachmentIds).ToList();
        await db.PipelineJobs.Where(j => entities.Contains(j.EntityId) && j.Status != PipelineJobStatus.Running).ExecuteDeleteAsync(ct);
        var llmEntities = docIds.Concat(appIds).ToList();
        await db.LlmBatchItems.Where(i => llmEntities.Contains(i.EntityId)).ExecuteDeleteAsync(ct);

        // Rows, children first (the foreign keys restrict).
        await db.Candidates.Where(c => cids.Contains(c.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.PrimaryDocumentId, (Guid?)null).SetProperty(c => c.MergedIntoId, (Guid?)null), ct);
        await db.CandidateConflicts.Where(c => cids.Contains(c.CandidateAId) || cids.Contains(c.CandidateBId) || docIds.Contains(c.DocumentId))
            .ExecuteDeleteAsync(ct);
        await db.ApplicationMessages.Where(m => appIds.Contains(m.ApplicationId) || erasedMessages.Contains(m.MessageId)).ExecuteDeleteAsync(ct);
        var applications = await db.Applications.Where(a => cids.Contains(a.CandidateId)).ExecuteDeleteAsync(ct);
        await db.CandidateIdentifiers.Where(i => cids.Contains(i.CandidateId)).ExecuteDeleteAsync(ct);
        await db.CandidateIdentifiers.Where(i => i.SourceDocumentId != null && docIds.Contains(i.SourceDocumentId.Value))
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.SourceDocumentId, (Guid?)null), ct);
        await db.CandidateSkills.Where(x => cids.Contains(x.CandidateId)).ExecuteDeleteAsync(ct);
        await db.CandidateExperience.Where(x => cids.Contains(x.CandidateId)).ExecuteDeleteAsync(ct);
        await db.CandidateEducation.Where(x => cids.Contains(x.CandidateId)).ExecuteDeleteAsync(ct);
        await db.CandidateLanguages.Where(x => cids.Contains(x.CandidateId)).ExecuteDeleteAsync(ct);
        await db.CandidateCertifications.Where(x => cids.Contains(x.CandidateId)).ExecuteDeleteAsync(ct);
        await db.CandidateNotes.Where(x => cids.Contains(x.CandidateId)).ExecuteDeleteAsync(ct);
        await db.Attachments.Where(a => attachmentIds.Contains(a.Id)).ExecuteDeleteAsync(ct);
        await db.CvDocumentFiles.Where(f => docIds.Contains(f.DocumentId)).ExecuteDeleteAsync(ct);
        var documents = await db.CvDocuments.Where(d => docIds.Contains(d.Id)).ExecuteDeleteAsync(ct);
        await db.Candidates.Where(c => cids.Contains(c.Id)).ExecuteDeleteAsync(ct);
        await db.MailMessages.Where(m => erasedMessages.Contains(m.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.DuplicateOfId, (Guid?)null), ct);
        var messages = await db.MailMessages.Where(m => erasedMessages.Contains(m.Id)).ExecuteDeleteAsync(ct);

        // File rows nobody else uses (the same bytes can belong to another person's application).
        var stillUsed = new HashSet<byte[]>(ByteArrayComparer.Instance);
        stillUsed.UnionWith(await db.Attachments.Where(a => a.FileSha256 != null && shaList.Contains(a.FileSha256)).Select(a => a.FileSha256!).ToListAsync(ct));
        stillUsed.UnionWith(await db.CvDocuments.Where(d => shaList.Contains(d.FileSha256)).Select(d => d.FileSha256).ToListAsync(ct));
        stillUsed.UnionWith(await db.CvDocuments.Where(d => shaList.Contains(d.SanitizedPdfSha256)).Select(d => d.SanitizedPdfSha256).ToListAsync(ct));
        stillUsed.UnionWith(await db.CvDocumentFiles.Where(f => shaList.Contains(f.FileSha256)).Select(f => f.FileSha256).ToListAsync(ct));
        var unused = shaList.Where(s => !stillUsed.Contains(s)).ToList();
        var files = await db.StoredFiles.Where(f => unused.Contains(f.Sha256)).ExecuteDeleteAsync(ct);

        foreach (var cid in cids)
            db.SearchOutbox.Add(new SearchOutboxEntry { EntityId = cid, Op = SearchOp.Delete, CreatedAt = clock.UtcNow });

        // The source mailboxes are read-only (rule 6), so the emails stay there: never take them in again.
        var keys = present.Select(m => Erasure.MessageKey(m.SourceId, m.ProviderMessageId))
            .Concat(present.Where(m => !string.IsNullOrWhiteSpace(m.InternetMessageId)).Select(m => Erasure.CopyKey(m.InternetMessageId!, m.FromAddress)))
            .Concat(entry.MessageKeys)
            .Distinct(ByteArrayComparer.Instance).ToList();
        var existingKeys = await db.ErasedMessages.Where(k => keys.Contains(k.Key)).Select(k => k.Key).ToListAsync(ct);
        foreach (var key in keys.Except(existingKeys, ByteArrayComparer.Instance))
            db.ErasedMessages.Add(new ErasedMessage { Key = key, ErasureId = entry.Id });

        entry.FileSha256s = Union(entry.FileSha256s, unused);
        entry.MessageIds = [.. entry.MessageIds.Union(erasedMessages)];
        entry.MessageKeys = [.. keys];
        return new Removed(candidates, documents, applications, messages, files);
    }

    private static byte[][] Union(IEnumerable<byte[]> a, IEnumerable<byte[]> b) => [.. a.Concat(b).Distinct(ByteArrayComparer.Instance)];
}

public sealed class ByteArrayComparer : IEqualityComparer<byte[]>
{
    public static readonly ByteArrayComparer Instance = new();
    public bool Equals(byte[]? x, byte[]? y) => x is null ? y is null : y is not null && x.AsSpan().SequenceEqual(y);
    public int GetHashCode(byte[] obj)
    {
        var hash = new HashCode();
        hash.AddBytes(obj);
        return hash.ToHashCode();
    }
}
