using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// Sends the test email an admin asked for on Admin → System email (ADR 0029), straight through the org's current
/// sender (not the outbox), so the page can show what the server answered. It goes to the requesting admin's own
/// address only. Runs in the Worker under the org's tenant (ADR 0003).
/// </summary>
public sealed partial class EmailSettingsTester(AppDbContext db, ITenantContext tenant, IEmailSenderResolver senders, IClock clock,
    ILogger<EmailSettingsTester> logger)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public async Task TestAsync(CancellationToken ct)
    {
        var orgId = tenant.OrgId;
        var now = clock.UtcNow;
        var row = await db.EmailSettings.AsNoTracking().SingleOrDefaultAsync(s => s.TestStatus == EmailTestStatus.Pending, ct);
        if (row is null) return;
        var requestedAt = row.TestRequestedAt;
        // Claim it, so two workers never both send.
        var claimed = await db.EmailSettings
            .Where(s => s.Id == row.Id && s.TestStatus == EmailTestStatus.Pending && s.TestRequestedAt == requestedAt
                        && (s.TestLeaseUntil == null || s.TestLeaseUntil < now))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.TestLeaseUntil, now + Lease), ct);
        if (claimed == 0) return;

        bool ok;
        string message;
        try
        {
            // AppUser is not tenant-filtered (ADR 0006): match the org explicitly.
            var to = await db.Users.Where(u => u.Id == row.TestRequestedBy && u.OrgId == orgId && u.IsActive)
                         .Select(u => u.Email).SingleOrDefaultAsync(ct)
                     ?? throw new EmailSendException("The admin who asked for the test no longer has an active account.");
            var sender = await senders.ForOrgAsync(orgId, ct);
            if (sender.Transport == "none")
                throw new EmailSendException("No email transport is set up: choose Microsoft 365 or SMTP, or ask the server owner to set a server default.");
            var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
            var name = OrgSettings.FromJson(org.SettingsJson).Branding.DisplayName;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            var mail = EmailTemplates.Test(string.IsNullOrWhiteSpace(name) ? org.Name : name);
            await sender.SendAsync(new OutgoingEmail(to, mail.Subject, mail.Text, mail.Html), cts.Token);
            ok = true;
            message = "Test email sent. Check the inbox (and the spam folder) of your account's address.";
        }
        catch (EmailSendException e)
        {
            ok = false;
            message = e.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ok = false;
            message = "The test timed out.";
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is not OperationCanceledException)
        {
            // MailKit parse errors can quote the address: keep only the type.
            ok = false;
            message = $"Unexpected error ({e.GetType().Name}).";
        }

        if (message.Length > EmailSettings.MaxMessageLength) message = message[..EmailSettings.MaxMessageLength];
        var done = clock.UtcNow;
        // Only if nothing changed meanwhile (a save or a new request resets the test).
        await db.EmailSettings.Where(s => s.Id == row.Id && s.TestStatus == EmailTestStatus.Pending && s.TestRequestedAt == requestedAt)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.TestStatus, ok ? EmailTestStatus.Succeeded : EmailTestStatus.Failed)
                .SetProperty(s => s.TestMessage, message)
                .SetProperty(s => s.TestCompletedAt, done)
                .SetProperty(s => s.TestLeaseUntil, (DateTimeOffset?)null), CancellationToken.None);
        Log.Tested(logger, orgId, ok);
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "System email test for org {OrgId}: {Ok}.")]
        public static partial void Tested(ILogger logger, Guid orgId, bool ok);
    }
}
