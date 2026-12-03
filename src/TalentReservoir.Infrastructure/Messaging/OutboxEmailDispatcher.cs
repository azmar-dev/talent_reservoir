using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// Sends due system_emails rows. Safe with several workers (FOR UPDATE SKIP LOCKED + lease) and safe to re-run.
/// Bodies hold single-use links, so they are cleared once a message is sent or gives up. Logs ids only.
/// </summary>
public sealed partial class OutboxEmailDispatcher(AppDbContext db, IEmailSender sender, IClock clock, ILogger<OutboxEmailDispatcher> logger)
{
    public const int BatchSize = 20;

    /// <summary>A claimed message is invisible to other passes for this long; if a send crashes, it comes back after it.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    /// <summary>Unsent messages older than this hold only expired links (invites last 24 h); their bodies are dropped.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <returns>How many messages were attempted.</returns>
    public async Task<int> DispatchDueAsync(CancellationToken ct)
    {
        await ExpireStaleAsync(ct);
        if (sender.Transport == "none") return 0;

        // 1. Claim a batch in a short transaction (lease), so sending happens outside any transaction and
        //    each result is committed on its own: a crash re-sends at most the one message in flight.
        List<SystemEmail> due;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var now = clock.UtcNow;
            // system_emails is a system table (no tenant filter); see SystemJobs.RawSqlAllowList.
            due = await db.SystemEmails.FromSqlInterpolated($"""
                SELECT * FROM system_emails
                WHERE status = 'Pending' AND next_attempt_at <= {now}
                ORDER BY next_attempt_at
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct);
            foreach (var email in due) email.NextAttemptAt = now + Lease;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        // 2. Send each one; any failure counts as an attempt, so no message can block the queue.
        foreach (var email in due)
        {
            try
            {
                await sender.SendAsync(new OutgoingEmail(email.ToAddress, email.Subject, email.TextBody ?? "", email.HtmlBody), ct);
                email.Status = SystemEmailStatus.Sent;
                email.SentAt = clock.UtcNow;
                email.LastError = null;
                ClearBody(email);
                Log.Sent(logger, email.Id, email.Kind);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // shutting down: the lease brings the message back later
            }
            catch (Exception e)
            {
                // EmailSendException messages are written to hold no addresses; for anything else keep only the type.
                var error = e is EmailSendException ? e.Message : e.GetType().Name;
                email.Attempts++;
                email.LastError = error.Length > 500 ? error[..500] : error;
                if (email.Attempts >= SystemEmail.MaxAttempts)
                {
                    email.Status = SystemEmailStatus.Failed;
                    ClearBody(email);
                    Log.GaveUp(logger, email.Id, email.Kind, email.Attempts, error);
                }
                else
                {
                    email.NextAttemptAt = clock.UtcNow + TimeSpan.FromMinutes(Math.Pow(2, email.Attempts)); // 2, 4, 8, 16, 32 min
                    Log.Retry(logger, email.Id, email.Kind, email.Attempts, error);
                }
            }
            await db.SaveChangesAsync(CancellationToken.None);
        }
        return due.Count;
    }

    /// <summary>Review L8: never keep live-looking links around in unsent rows (e.g. when no transport is configured).</summary>
    private async Task ExpireStaleAsync(CancellationToken ct)
    {
        var cutoff = clock.UtcNow - MaxAge;
        var expired = await db.SystemEmails
            .Where(e => e.Status == SystemEmailStatus.Pending && e.CreatedAt < cutoff)
            .ExecuteUpdateAsync(u => u
                .SetProperty(e => e.Status, SystemEmailStatus.Failed)
                .SetProperty(e => e.TextBody, (string?)null)
                .SetProperty(e => e.HtmlBody, (string?)null)
                .SetProperty(e => e.LastError, "Expired unsent after 24 hours."), ct);
        if (expired > 0) Log.Expired(logger, expired);
    }

    private static void ClearBody(SystemEmail email)
    {
        email.TextBody = null;
        email.HtmlBody = null;
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "System email {EmailId} ({Kind}) sent.")]
        public static partial void Sent(ILogger logger, Guid emailId, string kind);

        [LoggerMessage(Level = LogLevel.Warning, Message = "System email {EmailId} ({Kind}) attempt {Attempt} failed: {Error}. Will retry.")]
        public static partial void Retry(ILogger logger, Guid emailId, string kind, int attempt, string error);

        [LoggerMessage(Level = LogLevel.Error, Message = "System email {EmailId} ({Kind}) failed after {Attempt} attempts: {Error}.")]
        public static partial void GaveUp(ILogger logger, Guid emailId, string kind, int attempt, string error);

        [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} unsent system email(s) expired after 24 hours. Is email configured?")]
        public static partial void Expired(ILogger logger, int count);
    }
}
