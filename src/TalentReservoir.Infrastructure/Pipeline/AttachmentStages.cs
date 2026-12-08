using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Files;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Pipeline;

/// <summary>
/// message.attachments: lists a message's attachments (doc 03 §1.1 selection), stores one row per attachment and
/// queues each for download. Re-listing is a no-op for attachments already stored.
/// </summary>
public sealed class MessageAttachmentsStage(
    AppDbContext db, IEnumerable<IMailSource> sources, MailSourceSecrets secrets, PipelineScheduler scheduler, IIdGenerator ids, IClock clock)
    : IPipelineStage
{
    public string Kind => PipelineKinds.MessageAttachments;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var message = await db.MailMessages.SingleOrDefaultAsync(m => m.Id == entityId, ct);
        if (message is null || message.DuplicateOfId is not null) return StageOutcome.Done; // copies are not processed (doc 03 §1.4)
        var source = await db.MailSources.AsNoTracking().SingleAsync(s => s.Id == message.SourceId, ct);
        var provider = sources.FirstOrDefault(p => p.Kind == source.Kind)
                       ?? throw new MailSourceException($"{source.Kind} sources are not available.", permanent: true);

        var listed = await provider.ListAttachmentsAsync(secrets.ConfigOf(source), message.ProviderMessageId, ct);
        var selected = AttachmentSelection.Select(listed, a => a.IsInline, a => a.ContentType)
            .DistinctBy(a => a.Id, StringComparer.Ordinal)
            .Where(a => a.Id.Length <= Attachment.MaxProviderIdLength)
            .ToList();
        var known = await db.Attachments.Where(a => a.MessageId == message.Id).Select(a => a.ProviderAttachmentId).ToListAsync(ct);

        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var remote in selected.Where(r => !known.Contains(r.Id, StringComparer.Ordinal)))
        {
            var attachment = new Attachment
            {
                Id = ids.NewId(),
                MessageId = message.Id,
                ProviderAttachmentId = remote.Id,
                FileName = MailText.Clean(remote.Name, Attachment.MaxFileNameLength),
                DeclaredMime = MailText.Clean(remote.ContentType, Attachment.MaxMimeLength),
                DeclaredSize = Math.Max(0, remote.Size),
                Nested = remote.Nested,
                CreatedAt = now,
                UpdatedAt = now,
            };
            if (remote.Size > StoredFile.MaxBytes)
            {
                // Recorded and visible to admins, never downloaded (doc 03 §2).
                attachment.Status = AttachmentStatus.Rejected;
                attachment.RejectReason = RejectReasons.TooLarge;
                attachment.Error = "The file is larger than 25 MB.";
            }
            db.Attachments.Add(attachment);
            await db.SaveChangesAsync(ct);
            if (attachment.Status == AttachmentStatus.Pending)
                await scheduler.EnqueueAsync(PipelineKinds.AttachmentFetch, attachment.Id, priority, ct);
        }
        // Earlier rows that never got their download queued (e.g. a crash between steps) are queued again.
        foreach (var pending in await db.Attachments.Where(a => a.MessageId == message.Id && a.Status == AttachmentStatus.Pending)
                     .Select(a => a.Id).ToListAsync(ct))
            await scheduler.EnqueueAsync(PipelineKinds.AttachmentFetch, pending, priority, ct);

        message.AttachmentCount = selected.Count;
        message.AttachmentsListed = true;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask; // the failed job is the record
}

/// <summary>
/// attachment.fetch (doc 03 §3.1–2): streams the bytes from the mailbox into memory with a hard 25 MB cap while
/// hashing, stores them in cv-quarantine under their SHA-256, then checks the magic bytes against the allow-list.
/// Nothing here opens the file (rule 1).
/// </summary>
public sealed partial class AttachmentFetchStage(
    AppDbContext db, IEnumerable<IMailSource> sources, MailSourceSecrets secrets, IObjectStore store, FileStorage files, PipelineScheduler scheduler,
    AttachmentTransitions transitions, IClock clock, ILogger<AttachmentFetchStage> logger) : IPipelineStage
{
    public string Kind => PipelineKinds.AttachmentFetch;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == entityId, ct);
        if (attachment is null || attachment.Status != AttachmentStatus.Pending) return StageOutcome.Done;
        var message = await db.MailMessages.AsNoTracking().SingleAsync(m => m.Id == attachment.MessageId, ct);
        var source = await db.MailSources.AsNoTracking().SingleAsync(s => s.Id == message.SourceId, ct);
        var provider = sources.FirstOrDefault(p => p.Kind == source.Kind)
                       ?? throw new MailSourceException($"{source.Kind} sources are not available.", permanent: true);

        byte[] bytes;
        byte[] sha;
        await using (var remote = await provider.OpenAttachmentAsync(secrets.ConfigOf(source), message.ProviderMessageId, attachment.ProviderAttachmentId, ct))
        {
            var read = await ReadCappedAsync(remote, ct);
            if (read is null)
            {
                await transitions.RejectAsync(attachment, RejectReasons.TooLarge, "The file is larger than 25 MB.", ct);
                return StageOutcome.Done;
            }
            (bytes, sha) = read.Value;
        }
        if (bytes.Length == 0)
        {
            await transitions.RejectAsync(attachment, RejectReasons.Empty, "The file is empty.", ct);
            return StageOutcome.Done;
        }

        var type = FileSignature.Detect(bytes.AsSpan(0, Math.Min(bytes.Length, FileSignature.HeadLength)));
        var key = StoredFile.KeyFor(attachment.OrgId, sha);
        // An archived file keeps its archive copy; a purged one gets its bytes back (doc 03 §8).
        var known = await files.FindAsync(sha, ct);
        if (FileStorage.NeedsHotCopy(known) && !await store.ExistsAsync(Buckets.Quarantine, key, ct))
        {
            using var body = new MemoryStream(bytes, writable: false);
            await store.PutAsync(Buckets.Quarantine, key, body, "application/octet-stream", ct);
        }
        var file = known ?? await EnsureStoredFileAsync(attachment.OrgId, sha, bytes.LongLength, type?.Mime, type?.Extension, key, ct);
        if (file.Tier == StorageTier.Purged)
        {
            FileStorage.Rehydrated(file, StorageTier.Quarantine, key);
            await db.SaveChangesAsync(ct);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        attachment.FileSha256 = sha;
        if (type is null)
        {
            await transitions.RejectAsync(attachment, RejectReasons.UnsupportedType, "This file type is not accepted.", ct);
        }
        else if (file.AvStatus == AvStatus.Infected)
        {
            await transitions.InfectedAsync(attachment, file.AvSignature, ct); // the same bytes were caught before
        }
        else if (file.AvStatus == AvStatus.Clean)
        {
            await transitions.MoveAsync(attachment, AttachmentStatus.Scanned, ct); // scanned before: skip to extraction (doc 03 §3.1)
            await scheduler.EnqueueAsync(PipelineKinds.AttachmentExtract, attachment.Id, priority, ct);
        }
        else
        {
            await transitions.MoveAsync(attachment, AttachmentStatus.Downloaded, ct);
            await scheduler.EnqueueAsync(PipelineKinds.AttachmentScan, attachment.Id, priority, ct);
        }
        await tx.CommitAsync(ct);
        Log.Fetched(logger, attachment.Id, bytes.Length, type?.Family ?? "unsupported");
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => transitions.FailAsync(entityId, reason, ct);

    /// <summary>Reads at most 25 MB (+1 byte to notice more) and hashes on the way; null when the file is larger.</summary>
    private static async Task<(byte[] Bytes, byte[] Sha)?> ReadCappedAsync(Stream remote, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await remote.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > StoredFile.MaxBytes) return null;
            hash.AppendData(chunk, 0, n);
            buffer.Write(chunk, 0, n);
        }
        return (buffer.ToArray(), hash.GetHashAndReset());
    }

    private async Task<StoredFile> EnsureStoredFileAsync(Guid orgId, byte[] sha, long size, string? mime, string? ext, string key, CancellationToken ct)
    {
        var existing = await db.StoredFiles.SingleOrDefaultAsync(f => f.Sha256 == sha, ct);
        if (existing is not null) return existing;
        var file = new StoredFile
        {
            OrgId = orgId, Sha256 = sha, SizeBytes = size, MimeDetected = mime, OriginalExt = ext,
            Tier = StorageTier.Quarantine, ObjectKey = key, CreatedAt = clock.UtcNow,
        };
        db.StoredFiles.Add(file);
        try
        {
            await db.SaveChangesAsync(ct);
            return file;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(file).State = EntityState.Detached; // another worker stored the same bytes first
            return await db.StoredFiles.SingleAsync(f => f.Sha256 == sha, ct);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Attachment {AttachmentId}: {Bytes} bytes in quarantine ({Family}).")]
        public static partial void Fetched(ILogger logger, Guid attachmentId, int bytes, string family);
    }
}

/// <summary>
/// attachment.scan (doc 03 §3.3): ClamAV INSTREAM. Fails closed: if clamd cannot give a verdict the job is retried
/// and the file never moves on unscanned (ADR 0005). Infected files stay in quarantine, are never served, and raise
/// an admin alert (audit entry plus the alert list on Admin → Pipeline).
/// </summary>
public sealed partial class AttachmentScanStage(
    AppDbContext db, FileStorage files, IVirusScanner scanner, PipelineScheduler scheduler, AttachmentTransitions transitions,
    IClock clock, ILogger<AttachmentScanStage> logger) : IPipelineStage
{
    public string Kind => PipelineKinds.AttachmentScan;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == entityId, ct);
        if (attachment is null || attachment.Status != AttachmentStatus.Downloaded || attachment.FileSha256 is null) return StageOutcome.Done;
        var file = await db.StoredFiles.SingleAsync(f => f.Sha256 == attachment.FileSha256, ct);

        if (file.AvStatus is not (AvStatus.Clean or AvStatus.Infected))
        {
            var bytes = await QuarantineReader.ReadVerifiedAsync(files, file, ct);
            var verdict = await scanner.ScanAsync(bytes, ct); // VirusScanException → retry (fail closed)
            // ClamAV flags every encrypted PDF; with HeuristicScanPrecedence off a real signature would have won, and a PDF
            // that opens without a password was scanned in full. The extractor decides whether it needs one (ADR 0010).
            var encryptedPdf = !verdict.Clean && AttachmentTransitions.IsEncryptedPdf(verdict.Signature);
            file.AvStatus = verdict.Clean || encryptedPdf ? AvStatus.Clean : AvStatus.Infected;
            file.AvSignature = verdict.Clean ? null : Attachment.Truncate(verdict.Signature ?? "Unknown", StoredFile.MaxSignatureLength);
            file.AvScannedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (file.AvStatus == AvStatus.Clean)
        {
            await transitions.MoveAsync(attachment, AttachmentStatus.Scanned, ct);
            await scheduler.EnqueueAsync(PipelineKinds.AttachmentExtract, attachment.Id, priority, ct);
        }
        else
        {
            await transitions.InfectedAsync(attachment, file.AvSignature, ct);
        }
        await tx.CommitAsync(ct);
        if (file.AvStatus == AvStatus.Infected) Log.Flagged(logger, attachment.Id, file.AvSignature ?? "?");
        return StageOutcome.Done;
    }

    public async Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct)
    {
        var sha = await db.Attachments.Where(a => a.Id == entityId).Select(a => a.FileSha256).SingleOrDefaultAsync(ct);
        if (sha is not null)
            await db.StoredFiles.Where(f => f.Sha256 == sha && f.AvStatus == AvStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.AvStatus, AvStatus.Error), ct);
        await transitions.FailAsync(entityId, reason, ct);
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Attachment {AttachmentId} flagged by ClamAV ({Signature}). Its bytes stay in quarantine and are never served.")]
        public static partial void Flagged(ILogger logger, Guid attachmentId, string signature);
    }
}

/// <summary>
/// attachment.extract (doc 03 §3.4–5): sends clean bytes to the extractor sandbox, stores the sanitized PDF in
/// cv-clean and creates the cv_documents row. A file already extracted is linked without calling the extractor.
/// </summary>
public sealed partial class AttachmentExtractStage(
    AppDbContext db, IObjectStore store, FileStorage files, IDocumentExtractor extractor, AttachmentTransitions transitions, PipelineSettings settings,
    PipelineScheduler scheduler, IIdGenerator ids, IClock clock, ILogger<AttachmentExtractStage> logger) : IPipelineStage
{
    public string Kind => PipelineKinds.AttachmentExtract;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == entityId, ct);
        if (attachment is null || attachment.Status != AttachmentStatus.Scanned || attachment.FileSha256 is null) return StageOutcome.Done;
        var file = await db.StoredFiles.SingleAsync(f => f.Sha256 == attachment.FileSha256, ct);
        if (file.AvStatus != AvStatus.Clean)
            throw new InvalidOperationException("Only files ClamAV passed as clean go to the extractor."); // defence in depth

        var existing = await db.CvDocuments.Where(d => d.FileSha256 == file.Sha256).Select(d => (Guid?)d.Id).SingleOrDefaultAsync(ct)
                       ?? await db.CvDocumentFiles.Where(f => f.FileSha256 == file.Sha256).Select(f => (Guid?)f.DocumentId).SingleOrDefaultAsync(ct);
        if (existing is { } documentId)
        {
            await LinkAsync(attachment, documentId, priority, ct); // same bytes seen before: no extraction, no LLM call (doc 03 §5.1)
            return StageOutcome.Done;
        }

        var bytes = await QuarantineReader.ReadVerifiedAsync(files, file, ct);
        var result = await extractor.ExtractAsync(bytes, settings.MaxPages, ct); // ExtractorUnavailableException → retry
        if (result.Rejected)
        {
            if (result.RejectReason == RejectReasons.Encrypted)
            {
                // ClamAV could not see inside: never let this file count as scanned clean (review M3).
                file.AvStatus = AvStatus.Error;
                file.AvSignature = RejectReasons.NotScannableSignature;
            }
            await transitions.RejectAsync(attachment, result.RejectReason!, result.RejectMessage ?? "The file was refused.", ct);
            Log.Rejected(logger, attachment.Id, result.RejectReason!);
            return StageOutcome.Done;
        }

        var normalizedSha = SHA256.HashData(Encoding.UTF8.GetBytes(result.TextNormalized));
        if (result.TextNormalized.Length >= CvDocument.MinDedupTextLength
            && await db.CvDocuments.Where(d => d.TextNormalizedSha256 == normalizedSha && d.TextNormalizedLength >= CvDocument.MinDedupTextLength)
                .OrderBy(d => d.CreatedAt).Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct) is { } sameText)
        {
            // Same text in another file (e.g. re-exported): the same document, no LLM call (doc 03 §5.2).
            await using var linkTx = await db.Database.BeginTransactionAsync(ct);
            db.CvDocumentFiles.Add(new CvDocumentFile { DocumentId = sameText, FileSha256 = file.Sha256, LinkedAt = clock.UtcNow });
            file.OriginalExt ??= StoredFile.ExtensionForKind(result.Kind);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                await linkTx.RollbackAsync(ct); // linked by a concurrent worker: retry finds it
                return StageOutcome.Retry("The file was being linked by another worker.");
            }
            await LinkAsync(attachment, sameText, priority, ct);
            await linkTx.CommitAsync(ct);
            return StageOutcome.Done;
        }

        var pdfSha = SHA256.HashData(result.SanitizedPdf);
        var pdfKey = StoredFile.KeyFor(attachment.OrgId, pdfSha);
        var knownPdf = await files.FindAsync(pdfSha, ct);
        // Also when the same bytes are known as an original (quarantine tier): users are served from cv-clean only, and the
        // API's storage key cannot read cv-quarantine (rule 2).
        if ((FileStorage.NeedsHotCopy(knownPdf) || knownPdf is { Tier: StorageTier.Quarantine }) && !await store.ExistsAsync(Buckets.Clean, pdfKey, ct))
        {
            using var pdf = new MemoryStream(result.SanitizedPdf, writable: false);
            await store.PutAsync(Buckets.Clean, pdfKey, pdf, "application/pdf", ct);
        }

        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        file.OriginalExt ??= StoredFile.ExtensionForKind(result.Kind); // DOCX/DOC/ODT are known only now
        if (!await db.StoredFiles.AnyAsync(f => f.Sha256 == pdfSha, ct))
        {
            // Made by the extractor from rendered pages: it carries none of the original's active content.
            db.StoredFiles.Add(new StoredFile
            {
                OrgId = attachment.OrgId, Sha256 = pdfSha, SizeBytes = result.SanitizedPdf.LongLength, MimeDetected = "application/pdf",
                OriginalExt = "pdf", Tier = StorageTier.Clean, ObjectKey = pdfKey, AvStatus = AvStatus.Clean, CreatedAt = now,
            });
        }
        else if (knownPdf is { Tier: StorageTier.Purged })
        {
            FileStorage.Rehydrated(knownPdf, StorageTier.Clean, pdfKey); // the same sanitized PDF again: its bytes are back
        }
        var document = new CvDocument
        {
            Id = ids.NewId(),
            FileSha256 = file.Sha256,
            SanitizedPdfSha256 = pdfSha,
            TextSha256 = SHA256.HashData(Encoding.UTF8.GetBytes(result.Text)),
            TextNormalizedSha256 = normalizedSha,
            TextNormalizedLength = result.TextNormalized.Length,
            Kind = result.Kind,
            PageCount = result.Pages,
            PagesProcessed = result.PagesProcessed,
            Language = result.Language,
            OcrUsed = result.OcrUsed,
            TextContent = result.Text,
            ExtractWarnings = [.. result.Warnings],
            CreatedAt = now,
        };
        document.SetSimhash(SimHash.Compute(result.TextNormalized));
        db.CvDocuments.Add(document);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another worker extracted the same bytes at the same time: use its document.
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            var winner = await db.CvDocuments.Where(d => d.FileSha256 == file.Sha256).Select(d => d.Id).SingleAsync(ct);
            var fresh = await db.Attachments.SingleAsync(a => a.Id == entityId, ct);
            await LinkAsync(fresh, winner, priority, ct);
            return StageOutcome.Done;
        }
        attachment.DocumentId = document.Id;
        await transitions.MoveAsync(attachment, AttachmentStatus.Extracted, ct);
        // A new document: its type first (ADR 0027); the classify stage queues the full AI reading for CVs only.
        await scheduler.EnqueueAsync(PipelineKinds.DocumentClassify, document.Id, priority, ct);
        await scheduler.EnqueueAsync(PipelineKinds.AttachmentResolve, attachment.Id, priority, ct); // waits for the type
        await tx.CommitAsync(ct);
        Log.Extracted(logger, attachment.Id, document.Id, result.Pages, result.OcrUsed);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => transitions.FailAsync(entityId, reason, ct);

    private async Task LinkAsync(Attachment attachment, Guid documentId, short priority, CancellationToken ct)
    {
        // State change and next step together, so a crash in between cannot strand the attachment.
        var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await using (own)
        {
            attachment.DocumentId = documentId;
            await transitions.MoveAsync(attachment, AttachmentStatus.Extracted, ct);
            await scheduler.EnqueueAsync(PipelineKinds.AttachmentResolve, attachment.Id, priority, ct);
            if (own is not null) await own.CommitAsync(ct);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Attachment {AttachmentId} extracted to document {DocumentId} ({Pages} page(s), OCR: {Ocr}).")]
        public static partial void Extracted(ILogger logger, Guid attachmentId, Guid documentId, int pages, bool ocr);

        [LoggerMessage(Level = LogLevel.Information, Message = "Attachment {AttachmentId} rejected by the extractor ({Reason}).")]
        public static partial void Rejected(ILogger logger, Guid attachmentId, string reason);
    }
}

/// <summary>Attachment state changes shared by the stages, with the audit entries and alerts they need.</summary>
public sealed class AttachmentTransitions(AppDbContext db, AuditLog audit, IClock clock)
{
    /// <summary>ClamAV heuristics (clamd.conf Alert* options) that mean "refuse", not "malware" (doc 03 §3.3).</summary>
    public static bool IsEncryptedPdf(string? signature) =>
        signature is not null && signature.StartsWith("Heuristics.Encrypted.PDF", StringComparison.Ordinal);

    public static string? HeuristicReason(string? signature) => signature switch
    {
        null => null,
        _ when signature.StartsWith("Heuristics.Encrypted", StringComparison.Ordinal) => RejectReasons.Encrypted,
        _ when signature.StartsWith("Heuristics.OLE2.ContainsMacros", StringComparison.Ordinal) => RejectReasons.MacroEnabled,
        _ when signature.StartsWith("Heuristics.Limits.Exceeded", StringComparison.Ordinal) => RejectReasons.TooLarge,
        _ => null,
    };

    public async Task MoveAsync(Attachment attachment, AttachmentStatus status, CancellationToken ct)
    {
        attachment.Status = status;
        attachment.Error = null;
        attachment.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task RejectAsync(Attachment attachment, string reason, string message, CancellationToken ct)
    {
        attachment.Status = AttachmentStatus.Rejected;
        attachment.RejectReason = reason;
        attachment.Error = Attachment.Truncate(message, Attachment.MaxErrorLength);
        attachment.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Encrypted or macro heuristics become a rejection for manual review; anything else is an infected-file alert.</summary>
    public async Task InfectedAsync(Attachment attachment, string? signature, CancellationToken ct)
    {
        if (HeuristicReason(signature) is { } reason)
        {
            var message = reason switch
            {
                RejectReasons.Encrypted => "The file is password-protected. It needs manual review.",
                RejectReasons.MacroEnabled => "Documents with macros are not accepted.",
                _ => "The file is too large or too deeply nested to scan.",
            };
            await RejectAsync(attachment, reason, message, ct);
            return;
        }
        attachment.Status = AttachmentStatus.Infected;
        attachment.Error = Attachment.Truncate($"Flagged by the virus scanner: {signature ?? "unknown"}.", Attachment.MaxErrorLength);
        attachment.UpdatedAt = clock.UtcNow;
        audit.Record(AuditActions.FileInfected, "attachment", attachment.Id.ToString(),
            new { signature, sha256 = attachment.FileSha256 is { } s ? Convert.ToHexStringLower(s) : null, messageId = attachment.MessageId },
            userId: null, orgId: attachment.OrgId);
        await db.SaveChangesAsync(ct);
    }

    public async Task FailAsync(Guid attachmentId, string error, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var message = Attachment.Truncate(error, Attachment.MaxErrorLength);
        await db.Attachments
            .Where(a => a.Id == attachmentId && a.Status != AttachmentStatus.Extracted && a.Status != AttachmentStatus.Rejected && a.Status != AttachmentStatus.Infected)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, AttachmentStatus.Failed).SetProperty(a => a.Error, message).SetProperty(a => a.UpdatedAt, now), ct);
    }
}

internal static class QuarantineReader
{
    /// <summary>Reads an original (hot or archived) and checks it still matches its hash (bytes only, never opened).</summary>
    public static async Task<byte[]> ReadVerifiedAsync(FileStorage files, StoredFile file, CancellationToken ct)
    {
        var bytes = await files.ReadAllAsync(file, ct) ?? throw new InvalidOperationException("The file's bytes are no longer stored.");
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(file.Sha256))
            throw new InvalidOperationException("Quarantined bytes do not match their hash.");
        return bytes;
    }
}
