using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Admin → Blocked senders (ADR 0028): senders whose emails the app skips, each with the email that caused the
/// block, and unblocking. The source mailbox is never changed (rule 6).
/// </summary>
public static class BlockedSenderEndpoints
{
    public static IEndpointRouteBuilder MapBlockedSenderEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/blocked-senders").WithTags("Mail sources").RequireAuthorization(Policies.Admin)
            .WithMetadata(new BodySizeLimit(4 * 1024));
        g.MapGet("/", ListAsync).Produces<List<BlockedSenderRow>>().WithName("ListBlockedSenders");
        g.MapDelete("/{id:guid}", UnblockAsync).Produces(StatusCodes.Status204NoContent).WithName("UnblockSender");
        return app;
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken ct)
    {
        var rows = await db.BlockedSenders.AsNoTracking().OrderByDescending(b => b.BlockedAt)
            .Select(b => new BlockedSenderRow(b.Id, b.Address, b.CauseSubject, b.CauseReceivedAt, b.CauseFiles, b.CauseCandidateCode,
                b.BlockedAt, db.Users.Where(u => u.Id == b.BlockedBy).Select(u => u.DisplayName).FirstOrDefault(), b.LastSkippedAt))
            .ToListAsync(ct);
        return TypedResults.Ok(rows);
    }

    /// <summary>New emails from the sender are taken in again; emails already skipped come in only when the folder is read again from the start ("Read folder again").</summary>
    private static async Task<IResult> UnblockAsync(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var block = await db.BlockedSenders.SingleOrDefaultAsync(b => b.Id == id, ct);
        if (block is null) return TypedResults.NotFound();
        db.BlockedSenders.Remove(block);
        audit.Record(AuditActions.SenderUnblocked, "blocked_sender", block.Id.ToString(), new { candidate = block.CauseCandidateCode });
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }
}

public sealed record BlockedSenderRow(
    Guid Id, string Address, string? CauseSubject, DateTimeOffset? CauseReceivedAt, string[] CauseFiles, string? CauseCandidateCode,
    DateTimeOffset BlockedAt, string? BlockedByName, DateTimeOffset? LastSkippedAt);
