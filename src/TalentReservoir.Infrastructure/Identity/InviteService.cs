using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// Creates single-use invitations (doc 06 §1). A new invite for the same address replaces any pending one.
/// Used by Admin → Users (emails the link) and by the create-admin CLI (prints it).
/// </summary>
public sealed class InviteService(AppDbContext db, UserManager<AppUser> users, IClock clock, IIdGenerator ids,
    EmailOutbox outbox, LinkBuilder links, AuditLog audit, ITenantContext tenant, ICurrentRequest current)
{
    public sealed record Result(Guid? InviteId, DateTimeOffset? ExpiresAt, string? Link, string? Error);

    /// <summary>
    /// Setup link for an existing user after an admin reset (ADR 0006): choose a new password, then enrol a
    /// new authenticator. Replaces any pending link for that user. The caller sends it.
    /// </summary>
    public async Task<Result> CreateAccountSetupAsync(AppUser user, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var pending = await db.UserInvites
            .Where(i => i.UserId == user.Id && i.UsedAt == null && i.RevokedAt == null).ToListAsync(ct);
        foreach (var old in pending) old.RevokedAt = now;
        var token = SecureTokens.NewToken();
        var invite = new UserInvite
        {
            Id = ids.NewId(),
            OrgId = user.OrgId,
            UserId = user.Id,
            Email = user.Email!,
            Role = (await users.GetRolesAsync(user)).FirstOrDefault() ?? Roles.Recruiter,
            DisplayName = user.DisplayName,
            TokenHash = SecureTokens.Hash(token),
            CreatedAt = now,
            ExpiresAt = now + UserInvite.Lifetime,
            CreatedBy = current.UserId,
        };
        db.UserInvites.Add(invite);
        return new Result(invite.Id, invite.ExpiresAt, links.Invite(token), null);
    }

    public async Task<Result> CreateAsync(string email, string role, string? displayName, CancellationToken ct, bool sendEmail = true)
    {
        if (!Roles.IsValid(role)) return new Result(null, null, null, "Unknown role.");
        var normalized = email.Trim();
        if (await users.FindByEmailAsync(normalized) is not null)
            return new Result(null, null, null, "A user with this email already exists.");

        var orgId = tenant.OrgId;
        var now = clock.UtcNow;
        var pending = await db.UserInvites
            .Where(i => i.OrgId == orgId && i.Email == normalized && i.UsedAt == null && i.RevokedAt == null).ToListAsync(ct);
        foreach (var old in pending) old.RevokedAt = now;

        var token = SecureTokens.NewToken();
        var invite = new UserInvite
        {
            Id = ids.NewId(),
            OrgId = orgId,
            Email = normalized,
            Role = role,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(),
            TokenHash = SecureTokens.Hash(token),
            CreatedAt = now,
            ExpiresAt = now + UserInvite.Lifetime,
            CreatedBy = current.UserId,
        };
        db.UserInvites.Add(invite);

        var link = links.Invite(token);
        if (sendEmail)
        {
            var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
            var name = OrgSettings.FromJson(org.SettingsJson).Branding.DisplayName;
            outbox.Enqueue(orgId, normalized, EmailTemplates.Invite(string.IsNullOrWhiteSpace(name) ? org.Name : name, link, invite.ExpiresAt));
        }
        audit.Record(AuditActions.InviteCreated, "invite", invite.Id.ToString(), new { role, replaced = pending.Count, emailed = sendEmail }, orgId: orgId);
        await db.SaveChangesAsync(ct);
        return new Result(invite.Id, invite.ExpiresAt, link, null);
    }
}
