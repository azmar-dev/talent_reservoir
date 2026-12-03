using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// Sends due system_emails rows. Safe with several workers (FOR UPDATE SKIP LOCKED) and safe to re-run.
/// Bodies hold single-use links, so they are cleared once a message is sent or gives up. Logs ids only.
/// </summary>
public sealed partial class OutboxEmailDispatcher(AppDbContext db, IEmailSender sender, IClock clock, ILogger<OutboxEmailDispatcher> logger)
{
    public const int BatchSize = 20;

    /// <returns>How many messages were attempted.</returns>
    public async Task<int> DispatchDueAsync(CancellationToken ct)
    {
        if (sender.Transport == "none") return 0;

        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // system_emails is a system table (no tenant filter); see SystemJobs.RawSqlAllowList.
        var due = await db.SystemEmails.FromSqlInterpolated($"""
            SELECT * FROM system_emails
            WHERE status = 'Pending' AND next_attempt_at <= {now}
            ORDER BY next_attempt_at
            LIMIT {BatchSize}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);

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
            catch (EmailSendException e)
            {
                email.Attempts++;
                email.LastError = e.Message.Length > 500 ? e.Message[..500] : e.Message;
                if (email.Attempts >= SystemEmail.MaxAttempts)
                {
                    email.Status = SystemEmailStatus.Failed;
                    ClearBody(email);
                    Log.GaveUp(logger, email.Id, email.Kind, email.Attempts, e.Message);
                }
                else
                {
                    email.NextAttemptAt = clock.UtcNow + TimeSpan.FromMinutes(Math.Pow(2, email.Attempts)); // 2, 4, 8, 16, 32 min
                    Log.Retry(logger, email.Id, email.Kind, email.Attempts, e.Message);
                }
            }
            await db.SaveChangesAsync(ct); // per message, so a crash never re-sends ones already sent
        }
        await tx.CommitAsync(ct);
        return due.Count;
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
    }
}
