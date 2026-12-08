using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Mail;

public sealed record MailSyncSettings(TimeSpan PollInterval)
{
    public static readonly MailSyncSettings Default = new(TimeSpan.FromSeconds(60));
}

/// <summary>
/// One sync pass for one source, under that source's tenant (doc 03 §1.4). Each page of messages is stored
/// together with the sync position in one transaction, so an interrupted pass resumes where it stopped and a
/// re-run stores nothing twice (rule 10). Logs ids and counts only (rule 9).
/// </summary>
public sealed partial class MailSyncer(
    AppDbContext db, IEnumerable<IMailSource> sources, MailSourceSecrets secrets, JobCodeResolver resolver, IClock clock,
    IIdGenerator ids, MailSyncSettings settings, Backlog.LegacyAliasMatcher aliasMatcher, ILogger<MailSyncer> logger)
{
    /// <summary>Pages per pass (100 messages each), so a pass ends well inside its lease; a backlog continues next pass.</summary>
    public const int MaxPagesPerPass = 10;

    public sealed record Result(int Stored, int Seen, bool HasMore);

    /// <param name="lease">The lease the claimer took (null: not claimed, e.g. tests). Each page renews it and the
    /// pass stops if another worker holds it now (review L2).</param>
    public async Task<Result?> SyncAsync(Guid sourceId, CancellationToken ct, DateTimeOffset? lease = null)
    {
        var source = await db.MailSources.SingleOrDefaultAsync(s => s.Id == sourceId, ct);
        if (source is null || !source.Enabled) return null;
        if (lease is not null && source.SyncLeaseUntil != lease) return null;
        var stored = 0;
        var seen = 0;
        var more = false;
        try
        {
            var provider = sources.FirstOrDefault(p => p.Kind == source.Kind)
                           ?? throw new MailSourceException($"{source.Kind} sources are not available.", permanent: true);
            var config = secrets.ConfigOf(source);
            for (var page = 0; page < MaxPagesPerPass; page++)
            {
                var batch = await provider.FetchChangesAsync(config, source.SyncState, ct);
                seen += batch.Messages.Count;
                if (lease is not null)
                {
                    var renewed = clock.UtcNow + MailSourceClaimer.SyncLease;
                    var held = await db.MailSources.Where(s => s.Id == sourceId && s.SyncLeaseUntil == lease)
                        .ExecuteUpdateAsync(u => u.SetProperty(s => s.SyncLeaseUntil, renewed), ct);
                    if (held == 0) return new Result(stored, seen, false); // lost the lease: another worker continues
                    lease = renewed;
                    db.Entry(source).Property(s => s.SyncLeaseUntil).OriginalValue = renewed;
                    source.SyncLeaseUntil = renewed;
                }
                stored += await StorePageAsync(source, provider, config, batch, ct);
                more = batch.HasMore;
                if (!more) break;
            }

            var now = clock.UtcNow;
            source.LastSyncAt = now;
            source.LastSuccessAt = now;
            source.LastError = null;
            source.ConsecutiveFailures = 0;
            source.NextSyncAt = more ? now : now + settings.PollInterval;
            source.SyncLeaseUntil = null;
            await db.SaveChangesAsync(ct);
            Log.Synced(logger, source.Id, seen, stored, more);
            return new Result(stored, seen, more);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The settings changed during the pass: drop this page; the next pass starts from the new settings.
            Log.SettingsChanged(logger, sourceId);
            return new Result(stored, seen, false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            var message = e is MailSourceException m ? m.Message : $"Unexpected error ({e.GetType().Name}).";
            if (e is not MailSourceException) Log.Unexpected(logger, e, source.Id);
            else Log.Failed(logger, source.Id, message);
            db.ChangeTracker.Clear(); // drop a half-built page; stored pages are already committed
            var now = clock.UtcNow;
            var failures = source.ConsecutiveFailures + 1;
            var error = message.Length <= MailSource.MaxErrorLength ? message : message[..MailSource.MaxErrorLength];
            var version = source.ConfigVersion;
            await db.MailSources.Where(s => s.Id == sourceId && s.ConfigVersion == version).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.LastSyncAt, now)
                .SetProperty(s => s.LastError, error)
                .SetProperty(s => s.ConsecutiveFailures, failures)
                .SetProperty(s => s.NextSyncAt, now + MailSource.RetryDelay(failures, settings.PollInterval))
                .SetProperty(s => s.SyncLeaseUntil, (DateTimeOffset?)null), CancellationToken.None);
            return new Result(stored, seen, false);
        }
    }

    private async Task<int> StorePageAsync(MailSource source, IMailSource provider, MailSourceConfig config, SyncBatch batch, CancellationToken ct)
    {
        var candidates = batch.Messages
            .Where(m => MailSource.Classify(source.Mode, source.BackfillBefore, m.ReceivedAt).Keep)
            .DistinctBy(m => m.ProviderMessageId, StringComparer.Ordinal)
            .ToList();
        var providerIds = candidates.Select(m => m.ProviderMessageId).ToList();
        var known = providerIds.Count == 0 ? [] : await db.MailMessages.AsNoTracking()
            .Where(m => m.SourceId == source.Id && providerIds.Contains(m.ProviderMessageId)).Select(m => m.ProviderMessageId).ToListAsync(ct);
        var fresh = candidates.Where(m => !known.Contains(m.ProviderMessageId, StringComparer.Ordinal)).ToList();
        List<(Guid Id, string ProviderMessageId)> renumbered = [];
        if (source.Kind == MailSourceKind.Imap && fresh.Count > 0)
            (fresh, renumbered) = await RenumberedAsync(source, fresh, ct);
        // Emails of an erased candidate stay in the read-only mailbox (rule 6): never take them in again (doc 06 §8).
        if (fresh.Count > 0)
        {
            // By mailbox and provider id, and by Message-ID and sender (the same email via another mailbox, review P11 M3).
            static IEnumerable<byte[]> KeysOf(Guid sourceId, RemoteMessage m)
            {
                yield return Domain.Candidates.Erasure.MessageKey(sourceId, m.ProviderMessageId);
                // The sender as stored (cleaned), as the eraser hashes it (re-review L-C).
                if (m.InternetMessageId is { } imid && !string.IsNullOrWhiteSpace(imid))
                    yield return Domain.Candidates.Erasure.CopyKey(imid, MailText.Clean(m.FromAddress, MailMessage.MaxAddressLength));
            }
            var keys = fresh.SelectMany(m => KeysOf(source.Id, m)).ToList();
            var erased = (await db.ErasedMessages.AsNoTracking().Where(e => keys.Contains(e.Key)).Select(e => e.Key).ToListAsync(ct))
                .ToHashSet(Candidates.ByteArrayComparer.Instance);
            if (erased.Count > 0)
                fresh = [.. fresh.Where(m => !KeysOf(source.Id, m).Any(erased.Contains))];
        }
        // Senders an Admin blocked as a security risk (ADR 0028): skipped here only; the mailbox is not changed (rule 6).
        if (fresh.Count > 0)
        {
            var senders = fresh.Select(m => BlockedSender.Normalize(MailText.Clean(m.FromAddress, MailMessage.MaxAddressLength) ?? ""))
                .Where(a => a.Length > 0).Distinct().ToList();
            var blocked = await db.BlockedSenders.AsNoTracking().Where(b => senders.Contains(b.Address)).Select(b => b.Address).ToListAsync(ct);
            if (blocked.Count > 0)
            {
                var set = blocked.ToHashSet();
                fresh = [.. fresh.Where(m => !set.Contains(BlockedSender.Normalize(MailText.Clean(m.FromAddress, MailMessage.MaxAddressLength) ?? "")))];
                // Its own statement, not the page's tracked changes: an unblock meanwhile changes nothing here (review M4).
                var skippedAt = clock.UtcNow;
                await db.BlockedSenders.Where(b => blocked.Contains(b.Address)).ExecuteUpdateAsync(u => u.SetProperty(b => b.LastSkippedAt, skippedAt), ct);
            }
        }

        // Copies of the same email already stored from another mailbox (doc 03 §1.4).
        // The Message-ID is chosen by the sender, so a copy must also come from the same address (review L3).
        var internetIds = fresh.Select(m => m.InternetMessageId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var firstCopies = internetIds.Count == 0 ? new Dictionary<string, Guid>(StringComparer.Ordinal) : (await db.MailMessages.AsNoTracking()
                .Where(m => m.InternetMessageId != null && internetIds.Contains(m.InternetMessageId) && m.DuplicateOfId == null && m.SourceId != source.Id)
                .Select(m => new { m.InternetMessageId, m.FromAddress, m.Id, m.CreatedAt }).ToListAsync(ct))
            .GroupBy(m => CopyKey(m.InternetMessageId!, m.FromAddress), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).First().Id, StringComparer.Ordinal);

        var now = clock.UtcNow;
        var aliases = fresh.Any(m => MailSource.Classify(source.Mode, source.BackfillBefore, m.ReceivedAt).IsBacklog)
            ? await aliasMatcher.LoadAsync(ct) : new Dictionary<string, Guid>();
        var added = new List<MailMessage>();
        var jobs = new Dictionary<Guid, PipelineJob>();
        foreach (var m in fresh)
        {
            var (_, backlog) = MailSource.Classify(source.Mode, source.BackfillBefore, m.ReceivedAt);
            var message = new MailMessage
            {
                Id = ids.NewId(),
                SourceId = source.Id,
                ProviderMessageId = m.ProviderMessageId,
                InternetMessageId = m.InternetMessageId,
                ReceivedAt = m.ReceivedAt,
                FromAddress = MailText.Clean(m.FromAddress, MailMessage.MaxAddressLength),
                FromName = MailText.Clean(m.FromName, MailMessage.MaxNameLength),
                Subject = MailText.Clean(m.Subject, MailMessage.MaxSubjectLength),
                BodyTextSnippet = MailText.Clean(m.BodyPreview, MailMessage.MaxSnippetLength),
                IsBacklog = backlog,
                CreatedAt = now,
            };
            message.SubjectKey = Domain.Backlog.SubjectKey.From(message.Subject, message.FromName);
            if (m.InternetMessageId is { } imid && firstCopies.TryGetValue(CopyKey(imid, message.FromAddress), out var first))
            {
                message.DuplicateOfId = first; // the first copy carries attribution and attachments
            }
            else
            {
                if (m.InternetMessageId is { } id) firstCopies[CopyKey(id, message.FromAddress)] = message.Id;
                if (!backlog && await resolver.AttributeAsync(message.Subject, message.BodyTextSnippet, ct) is { } job)
                {
                    message.JobId = job.JobId;
                    message.JobMatch = job.Match;
                }
                // Backlog messages: a legacy alias of one job attributes them now; the rest wait for the backlog import (doc 03 §7).
                else if (backlog && message.SubjectKey.Length > 0 && aliases.TryGetValue(message.SubjectKey, out var aliased))
                {
                    message.JobId = aliased;
                    message.JobMatch = JobMatch.Probable;
                }
                if (m.HasAttachments)
                {
                    // One bad message must not block the mailbox (review H1): store it and let Phase 4 list again.
                    try
                    {
                        var attachments = await provider.ListAttachmentsAsync(config, m.ProviderMessageId, ct);
                        message.AttachmentCount = AttachmentSelection.Select(attachments, a => a.IsInline, a => a.ContentType).Count;
                    }
                    catch (MailSourceException e)
                    {
                        message.AttachmentsListed = false;
                        Log.AttachmentsSkipped(logger, source.Id, message.Id, e.Message);
                    }
                    if (message.AttachmentCount > 0 || !message.AttachmentsListed)
                        jobs[message.Id] = NewAttachmentsJob(message, now); // the threat pipeline takes it from here (Phase 4)
                }
            }
            added.Add(message);
            db.MailMessages.Add(message);
            if (jobs.TryGetValue(message.Id, out var attachmentsJob)) db.PipelineJobs.Add(attachmentsJob);
        }
        source.SyncState = batch.NextState;
        try
        {
            await db.SaveChangesAsync(ct);
            return added.Count;
        }
        catch (DbUpdateException e) when (e is not DbUpdateConcurrencyException)
        {
            // Something in one message was refused: store the rest one by one, then move on (review H1).
            return await StoreOneByOneAsync(source, batch.NextState, added, jobs, renumbered, ct);
        }
    }

    /// <summary>
    /// IMAP (ADR 0022): when the server renumbers a folder (a new UIDVALIDITY), the rescan meets mail it already has under
    /// new UIDs. A stored message of this source with the same Message-ID and sender is that message: it keeps its row
    /// and takes the new id (so attachment downloads still find it), and nothing is stored twice.
    /// </summary>
    private async Task<(List<RemoteMessage> Fresh, List<(Guid Id, string ProviderMessageId)> Moved)> RenumberedAsync(
        MailSource source, List<RemoteMessage> fresh, CancellationToken ct)
    {
        var internetIds = fresh.Select(m => m.InternetMessageId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (internetIds.Count == 0) return (fresh, []);
        var stored = await db.MailMessages
            .Where(m => m.SourceId == source.Id && m.InternetMessageId != null && internetIds.Contains(m.InternetMessageId))
            .ToListAsync(ct);
        if (stored.Count == 0) return (fresh, []);
        var byKey = stored.GroupBy(m => CopyKey(m.InternetMessageId!, m.FromAddress), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.CreatedAt).ToList(), StringComparer.Ordinal);
        var rest = new List<RemoteMessage>();
        var renumbered = new List<(Guid, string)>();
        foreach (var m in fresh)
        {
            var key = m.InternetMessageId is { } imid ? CopyKey(imid, MailText.Clean(m.FromAddress, MailMessage.MaxAddressLength)) : null;
            // Only a row read under other numbers (another UIDVALIDITY, server or folder) is this message renumbered. A row
            // under the current numbers is a different delivery that reuses the Message-ID: it keeps its id, and the new
            // one is stored (review M1).
            var numbers = Numbers(m.ProviderMessageId);
            var match = key is not null && byKey.TryGetValue(key, out var rows)
                ? rows.FirstOrDefault(r => Numbers(r.ProviderMessageId) != numbers) : null;
            if (match is not null && numbers is not null)
            {
                match.ProviderMessageId = m.ProviderMessageId; // saved with the page
                renumbered.Add((match.Id, m.ProviderMessageId));
                byKey[key!].Remove(match);
            }
            else rest.Add(m);
        }
        return (rest, renumbered);
    }

    /// <summary>The numbering an IMAP id was read under (server/folder tag and UIDVALIDITY), or null if not an IMAP id.</summary>
    private static string? Numbers(string providerMessageId) =>
        ImapMailSource.ParseId(providerMessageId) is var (tag, validity, _) ? tag + ":" + validity.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    private async Task<int> StoreOneByOneAsync(
        MailSource source, string? nextState, List<MailMessage> messages, Dictionary<Guid, PipelineJob> jobs,
        List<(Guid Id, string ProviderMessageId)> renumbered, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        // The renumbered rows were saved with the failed page: give them their new ids here (ADR 0022).
        foreach (var (id, providerId) in renumbered)
            await db.MailMessages.Where(m => m.Id == id && m.SourceId == source.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.ProviderMessageId, providerId), ct);
        var stored = 0;
        foreach (var message in messages)
        {
            db.MailMessages.Add(message);
            if (jobs.TryGetValue(message.Id, out var job)) db.PipelineJobs.Add(job);
            try
            {
                await db.SaveChangesAsync(ct);
                stored++;
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                Log.MessageRefused(logger, source.Id);
            }
        }
        db.MailSources.Attach(source);
        source.SyncState = nextState;
        db.Entry(source).Property(s => s.SyncState).IsModified = true;
        await db.SaveChangesAsync(ct);
        return stored;
    }

    private PipelineJob NewAttachmentsJob(MailMessage message, DateTimeOffset now) => new()
    {
        Id = ids.NewId(),
        Kind = PipelineKinds.MessageAttachments,
        EntityId = message.Id,
        Priority = message.IsBacklog ? PipelinePriority.Backlog : PipelinePriority.Live,
        RunAfter = now,
        CreatedAt = now,
    };

    private static string CopyKey(string internetMessageId, string? from) => internetMessageId + "\n" + (from ?? "").ToUpperInvariant();


    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Mail source {SourceId}: {Seen} message(s) seen, {Stored} new, more pending: {More}.")]
        public static partial void Synced(ILogger logger, Guid sourceId, int seen, int stored, bool more);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Mail source {SourceId} sync failed: {Reason}")]
        public static partial void Failed(ILogger logger, Guid sourceId, string reason);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Mail source {SourceId}: attachments of message {MessageId} could not be listed: {Reason}")]
        public static partial void AttachmentsSkipped(ILogger logger, Guid sourceId, Guid messageId, string reason);

        [LoggerMessage(Level = LogLevel.Error, Message = "Mail source {SourceId}: the database refused one message; it was skipped.")]
        public static partial void MessageRefused(ILogger logger, Guid sourceId);

        [LoggerMessage(Level = LogLevel.Information, Message = "Mail source {SourceId}: settings changed during the sync; the page was dropped.")]
        public static partial void SettingsChanged(ILogger logger, Guid sourceId);

        [LoggerMessage(Level = LogLevel.Error, Message = "Mail source {SourceId} sync failed unexpectedly.")]
        public static partial void Unexpected(ILogger logger, Exception e, Guid sourceId);
    }
}

/// <summary>Runs a requested connection test in the Worker and stores the outcome (ADR 0003, ADR 0009).</summary>
public sealed partial class MailSourceTester(
    AppDbContext db, IEnumerable<IMailSource> sources, MailSourceSecrets secrets, IClock clock, ILogger<MailSourceTester> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public async Task TestAsync(Guid sourceId, CancellationToken ct)
    {
        var source = await db.MailSources.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sourceId && s.TestStatus == MailSourceTestStatus.Pending, ct);
        if (source is null) return;
        var requestedAt = source.TestRequestedAt;
        ConnectionTestResult result;
        try
        {
            var provider = sources.FirstOrDefault(p => p.Kind == source.Kind)
                           ?? throw new MailSourceException($"{source.Kind} sources are not available.", permanent: true);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            var config = secrets.ConfigOf(source);
            // A consent that came back with its code (review A-L3: one still in progress is left alone).
            var pending = source.AuthPendingEncrypted is { Length: > 0 } cipher && provider is GmailMailSource
                ? secrets.UnprotectPending(source.OrgId, source.Id, cipher)
                : null;
            result = pending is { Code: not null, Verifier: not null } && provider is GmailMailSource gmail
                ? await CompleteConsentAsync(source, config, pending, gmail, cts.Token)
                : await provider.TestAsync(config, cts.Token);
        }
        catch (MailSourceException e)
        {
            result = new ConnectionTestResult(false, e.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = new ConnectionTestResult(false, "The test timed out.");
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log.Unexpected(logger, e, sourceId);
            result = new ConnectionTestResult(false, $"Unexpected error ({e.GetType().Name}).");
        }

        var status = result.Ok ? MailSourceTestStatus.Succeeded : MailSourceTestStatus.Failed;
        var message = result.Message.Length <= MailSource.MaxErrorLength ? result.Message : result.Message[..MailSource.MaxErrorLength];
        var now = clock.UtcNow;
        // Only if the settings did not change meanwhile (a new request resets test_requested_at).
        await db.MailSources.Where(s => s.Id == sourceId && s.TestStatus == MailSourceTestStatus.Pending && s.TestRequestedAt == requestedAt)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.TestStatus, status)
                .SetProperty(s => s.TestMessage, message)
                .SetProperty(s => s.ImapSeenCertificate, result.UntrustedCertificate) // offered to the admin to pin (ADR 0022)
                .SetProperty(s => s.TestCompletedAt, now)
                .SetProperty(s => s.TestLeaseUntil, (DateTimeOffset?)null), CancellationToken.None);
        Log.Tested(logger, sourceId, result.Ok);
    }

    /// <summary>
    /// A Google consent came back (ADR 0019): trade its code for a refresh token, test it, and store it only if the test
    /// passes (review A-L2: a token for the wrong account or with broader scopes is dropped, never kept). The code is
    /// single use: the pending consent is claimed atomically first, so only one test redeems it (review A-M2).
    /// Conditional on config_version: settings changed meanwhile mean this consent belongs to old settings.
    /// </summary>
    private async Task<ConnectionTestResult> CompleteConsentAsync(MailSource source, MailSourceConfig config, MailAuthPending pending,
        GmailMailSource gmail, CancellationToken ct)
    {
        var claimed = await db.MailSources
            .Where(s => s.Id == source.Id && s.ConfigVersion == source.ConfigVersion && s.AuthPendingEncrypted == source.AuthPendingEncrypted)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AuthPendingEncrypted, (byte[]?)null), CancellationToken.None);
        if (claimed != 1)
            return new ConnectionTestResult(false, "This Google consent was already used or the settings changed. Click \"Connect Google account\" again.");
        var refresh = await gmail.ExchangeCodeAsync(config.Credentials, pending.Code!, pending.Verifier!, ct);
        var candidate = config with { Credentials = config.Credentials with { RefreshToken = refresh } };
        var result = await gmail.TestAsync(candidate, ct);
        if (!result.Ok) return result;

        var stored = secrets.Unprotect(source.OrgId, source.Id, source.ConfigEncrypted) with { RefreshToken = refresh };
        var cipher = secrets.Protect(source.OrgId, source.Id, stored);
        var summary = $"Google account connected {clock.UtcNow:yyyy-MM-dd}";
        var saved = await db.MailSources.Where(s => s.Id == source.Id && s.ConfigVersion == source.ConfigVersion)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.ConfigEncrypted, cipher)
                .SetProperty(s => s.CredentialSummary, summary), CancellationToken.None);
        if (saved == 0) return new ConnectionTestResult(false, "The source's settings changed meanwhile. Connect again.");
        Log.Consented(logger, source.Id);
        return result;
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Mail source {SourceId}: Google consent stored.")]
        public static partial void Consented(ILogger logger, Guid sourceId);

        [LoggerMessage(Level = LogLevel.Information, Message = "Mail source {SourceId} connection test: ok = {Ok}.")]
        public static partial void Tested(ILogger logger, Guid sourceId, bool ok);

        [LoggerMessage(Level = LogLevel.Error, Message = "Mail source {SourceId} connection test failed unexpectedly.")]
        public static partial void Unexpected(ILogger logger, Exception e, Guid sourceId);
    }
}
