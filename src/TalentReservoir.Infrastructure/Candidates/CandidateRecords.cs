using System.Numerics;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Candidates;

/// <summary>Shared candidate bookkeeping: cached counters, primary document, identifiers and search outbox.</summary>
public sealed class CandidateRecords(AppDbContext db, IClock clock, Pipeline.PipelineScheduler scheduler)
{
    public const int MaxSimhashDistance = 3;

    /// <summary>
    /// Recomputes what doc 03 §5 caches on the candidate: times received (distinct messages), first/last seen, jobs aimed,
    /// and the primary document (the version first received most recently). Queues a search upsert.
    /// </summary>
    public async Task RefreshAsync(Candidate candidate, CancellationToken ct)
    {
        var deliveries = await db.ApplicationMessages
            .Join(db.Applications, m => m.ApplicationId, a => a.Id, (m, a) => new { m.MessageId, a.CandidateId, a.DocumentId, a.JobId })
            .Where(x => x.CandidateId == candidate.Id)
            .Join(db.MailMessages, x => x.MessageId, m => m.Id, (x, m) => new { x.MessageId, x.DocumentId, x.JobId, m.ReceivedAt })
            .ToListAsync(ct);
        candidate.TimesReceived = deliveries.Select(d => d.MessageId).Distinct().Count();
        if (deliveries.Count > 0)
        {
            candidate.FirstSeenAt = deliveries.Min(d => d.ReceivedAt);
            candidate.LastSeenAt = deliveries.Max(d => d.ReceivedAt);
        }
        candidate.JobIds = [.. deliveries.Where(d => d.JobId is not null).Select(d => d.JobId!.Value).Distinct().Order()];

        // Only CVs: certificates and letters (ADR 0027) are the person's other documents, never the CV people see first.
        var documents = await db.CvDocuments.Where(d => d.CandidateId == candidate.Id && d.DocType == DocumentType.Cv).Select(d => d.Id).ToListAsync(ct);
        // A document under an open identity conflict never becomes the CV people see first (it may not be this person's).
        var disputed = await db.CandidateConflicts.Where(c => c.Status == ConflictStatus.Open && documents.Contains(c.DocumentId))
            .Select(c => c.DocumentId).Distinct().ToListAsync(ct);
        var eligible = documents.Count > disputed.Count ? documents.Except(disputed).ToList() : documents;
        var previousPrimary = candidate.PrimaryDocumentId;
        candidate.PrimaryDocumentId = deliveries.Where(d => eligible.Contains(d.DocumentId))
            .GroupBy(d => d.DocumentId)
            .Select(g => (Id: (Guid?)g.Key, First: g.Min(d => d.ReceivedAt)))
            .OrderByDescending(x => x.First).ThenByDescending(x => x.Id)
            .Select(x => x.Id).FirstOrDefault() ?? eligible.FirstOrDefault() as Guid?;
        if (documents.Count == 0) candidate.PrimaryDocumentId = null;
        if (candidate.PrimaryDocumentId != previousPrimary && candidate.PrimaryDocumentId is not null && candidate.MergedIntoId is null)
            await scheduler.EnqueueAsync(PipelineKinds.CandidateProfile, candidate.Id, PipelinePriority.Live, ct); // profile follows the primary CV

        var identifiers = await db.CandidateIdentifiers.Where(i => i.CandidateId == candidate.Id)
            .OrderBy(i => i.CreatedAt).Select(i => new { i.Kind, i.ValueNormalized }).ToListAsync(ct);
        candidate.PrimaryEmail = identifiers.FirstOrDefault(i => i.Kind == IdentifierKind.Email)?.ValueNormalized;
        candidate.PrimaryPhoneE164 = identifiers.FirstOrDefault(i => i.Kind == IdentifierKind.Phone)?.ValueNormalized;
        candidate.UpdatedAt = clock.UtcNow;
        Outbox(candidate.Id, candidate.MergedIntoId is null ? SearchOp.Upsert : SearchOp.Delete);
    }

    public void Outbox(Guid candidateId, SearchOp op) =>
        db.SearchOutbox.Add(new SearchOutboxEntry { EntityId = candidateId, Op = op, CreatedAt = clock.UtcNow });

    /// <summary>Adds the identifiers nobody owns yet; returns the ones owned by another candidate.</summary>
    public async Task<List<CandidateIdentifier>> ClaimIdentifiersAsync(Guid candidateId, Guid documentId, IReadOnlyList<FoundContact> found, CancellationToken ct)
    {
        var owned = await OwnersAsync(found, ct);
        var others = new List<CandidateIdentifier>();
        foreach (var c in found)
        {
            var existing = owned.FirstOrDefault(o => o.Kind == c.Kind && o.ValueNormalized == c.Normalized);
            if (existing is { Shared: true }) continue; // shared: never claimed, never matched
            if (existing is null)
            {
                var added = new CandidateIdentifier
                {
                    CandidateId = candidateId, Kind = c.Kind, ValueNormalized = c.Normalized, SourceDocumentId = documentId, CreatedAt = clock.UtcNow,
                };
                db.CandidateIdentifiers.Add(added);
                owned.Add(added);
            }
            else if (existing.CandidateId != candidateId)
            {
                others.Add(existing);
            }
        }
        return others;
    }

    /// <summary>The rows for these identifiers, shared ones included (callers that match skip <c>Shared</c>).</summary>
    public async Task<List<CandidateIdentifier>> OwnersAsync(IReadOnlyList<FoundContact> found, CancellationToken ct)
    {
        if (found.Count == 0) return [];
        var values = found.Select(f => f.Normalized).Distinct().ToList();
        var rows = await db.CandidateIdentifiers.Where(i => values.Contains(i.ValueNormalized)).ToListAsync(ct);
        return rows.Where(r => found.Any(f => f.Kind == r.Kind && f.Normalized == r.ValueNormalized)).ToList();
    }

    /// <summary>The closest earlier document within <see cref="MaxSimhashDistance"/> bits that has a candidate (doc 03 §5.3).</summary>
    public async Task<CvDocument?> NearDuplicateAsync(CvDocument document, CancellationToken ct)
    {
        if (document.TextNormalizedLength < CvDocument.MinDedupTextLength) return null;
        var (b0, b1, b2, b3) = (document.SimhashBand0, document.SimhashBand1, document.SimhashBand2, document.SimhashBand3);
        var candidates = await db.CvDocuments.AsNoTracking()
            .Where(d => d.Id != document.Id && d.CandidateId != null && d.TextNormalizedLength >= CvDocument.MinDedupTextLength
                        && (d.SimhashBand0 == b0 || d.SimhashBand1 == b1 || d.SimhashBand2 == b2 || d.SimhashBand3 == b3))
            .OrderByDescending(d => d.CreatedAt)
            .Select(d => new { d.Id, d.CandidateId, d.Simhash, d.CreatedAt })
            .Take(2000)
            .ToListAsync(ct);
        var best = candidates
            .Select(d => (d.Id, Distance: BitOperations.PopCount(unchecked((ulong)(d.Simhash ^ document.Simhash))), d.CreatedAt))
            .Where(d => d.Distance <= MaxSimhashDistance)
            .OrderBy(d => d.Distance).ThenByDescending(d => d.CreatedAt)
            .FirstOrDefault();
        return best.Id == Guid.Empty ? null : await db.CvDocuments.AsNoTracking().SingleAsync(d => d.Id == best.Id, ct);
    }

    /// <summary>Follows soft merges to the candidate that is still live.</summary>
    public async Task<Candidate> LiveAsync(Guid candidateId, CancellationToken ct)
    {
        var candidate = await db.Candidates.SingleAsync(c => c.Id == candidateId, ct);
        for (var hops = 0; candidate.MergedIntoId is { } next && hops < 20; hops++)
            candidate = await db.Candidates.SingleAsync(c => c.Id == next, ct);
        return candidate;
    }
}
