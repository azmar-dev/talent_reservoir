using System.Globalization;
using System.Text;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Export;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>Admin → Users, Organization, Audit (doc 06 §1, §6, §7; doc 10 Phase 1).</summary>
public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").WithTags("Admin").RequireAuthorization(Policies.Admin);

        admin.MapGet("/users", ListUsersAsync).Produces<List<UserSummary>>().WithName("ListUsers");
        admin.MapPut("/users/{id:guid}/role", ChangeRoleAsync).Validate<RoleRequest>().WithName("ChangeUserRole");
        admin.MapPost("/users/{id:guid}/deactivate", (Guid id, UserAdmin ua, CancellationToken ct) => ua.SetActiveAsync(id, false, ct)).WithName("DeactivateUser");
        admin.MapPost("/users/{id:guid}/activate", (Guid id, UserAdmin ua, CancellationToken ct) => ua.SetActiveAsync(id, true, ct)).WithName("ActivateUser");
        admin.MapPost("/users/{id:guid}/unlock", UnlockAsync).WithName("UnlockUser");
        admin.MapPost("/users/{id:guid}/reset-2fa", ResetTwoFactorAsync).RequireAuthorization(Policies.StepUp).WithName("ResetUserTwoFactor");

        admin.MapGet("/invites", ListInvitesAsync).Produces<List<InviteSummary>>().WithName("ListInvites");
        admin.MapPost("/invites", CreateInviteAsync).Validate<InviteRequest>().Produces<InviteCreated>().WithName("CreateInvite");
        admin.MapDelete("/invites/{id:guid}", RevokeInviteAsync).WithName("RevokeInvite");

        admin.MapGet("/organization", GetOrganizationAsync).Produces<OrganizationResponse>().WithName("GetOrganization");
        admin.MapPut("/organization", UpdateOrganizationAsync).Validate<OrganizationRequest>().WithName("UpdateOrganization");

        admin.MapGet("/audit", ListAuditAsync).Produces<AuditPage>().WithName("ListAudit");
        admin.MapGet("/audit/export", ExportAuditAsync).Produces(StatusCodes.Status200OK, contentType: "text/csv").WithName("ExportAudit");
        return app;
    }

    // ---- users -----------------------------------------------------------------------------------

    private static async Task<IResult> ListUsersAsync(UserDirectory directory, IClock clock, CancellationToken ct)
    {
        var roles = await directory.RolesByUserAsync(ct);
        var now = clock.UtcNow;
        var users = await directory.Users.AsNoTracking().OrderBy(u => u.DisplayName).ToListAsync(ct);
        return TypedResults.Ok(users.Select(u => new UserSummary(u.Id, u.Email!, u.DisplayName, roles.GetValueOrDefault(u.Id, ""),
            u.IsActive, u.TwoFactorEnabled, u.LockoutEnd is { } end && end > now, u.CreatedAt, u.LastLoginAt)).ToList());
    }

    private static async Task<IResult> ChangeRoleAsync(Guid id, RoleRequest req, UserDirectory directory, UserManager<AppUser> users,
        SessionService sessions, ICurrentRequest current, AuditLog audit, AppDbContext db, HttpContext http, IClock clock, CancellationToken ct)
    {
        if (req.Role == Roles.Admin && StepUpMissing(http, clock) is { } stepUp) return stepUp;
        var user = await directory.FindAsync(id, ct);
        if (user is null) return TypedResults.NotFound();
        var oldRole = await directory.RoleOfAsync(user);
        if (oldRole == req.Role) return TypedResults.NoContent();
        if (oldRole == Roles.Admin && user.IsActive && await directory.CountActiveAdminsAsync(ct) <= 1)
            return Problem(StatusCodes.Status409Conflict, "last_admin", "The organization must keep at least one active administrator.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (oldRole is not null) await users.RemoveFromRoleAsync(user, oldRole);
        await users.AddToRoleAsync(user, req.Role);
        if (oldRole == Roles.HiringManager)
            await JobAccessCleanup.RevokeForUserAsync(db, audit, user.Id, "role_changed", ct);
        await users.UpdateSecurityStampAsync(user);
        // Role claims live in the cookie: end the user's sessions so the new role applies at once.
        await sessions.RevokeAllAsync(user.Id, user.Id == current.UserId ? current.SessionId : null, "role_changed", ct);
        audit.Record(AuditActions.RoleChanged, "user", user.Id.ToString(), new { from = oldRole, to = req.Role });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> UnlockAsync(Guid id, UserDirectory directory, UserManager<AppUser> users, AuditLog audit, AppDbContext db, CancellationToken ct)
    {
        var user = await directory.FindAsync(id, ct);
        if (user is null) return TypedResults.NotFound();
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        audit.Record(AuditActions.AccountUnlocked, "user", user.Id.ToString());
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ResetTwoFactorAsync(Guid id, UserDirectory directory, UserManager<AppUser> users, SessionService sessions,
        ICurrentRequest current, EmailOutbox outbox, InviteService invites, AuditLog audit, AppDbContext db, CancellationToken ct)
    {
        if (id == current.UserId)
            return Problem(StatusCodes.Status409Conflict, "self", "Use Security → Authenticator app to change your own.");
        var user = await directory.FindAsync(id, ct);
        if (user is null) return TypedResults.NotFound();

        await using var tx = await db.Database.BeginTransactionAsync(ct); // every factor goes, with its audit entry, or none (review L4)
        await users.SetTwoFactorEnabledAsync(user, false);
        await users.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "AuthenticatorKey");
        await users.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "RecoveryCodes");
        await users.RemoveAllPasskeysAsync(user); // a reset resets every second factor (ADR 0021)
        await users.UpdateSecurityStampAsync(user);
        await sessions.RevokeAllAsync(user.Id, keep: null, "2fa_reset_by_admin", ct);
        // The user gets a single-use setup link (new password + new authenticator): the old password alone
        // must not be enough to enrol a new authenticator (review M3, ADR 0006).
        var setup = await invites.CreateAccountSetupAsync(user, ct);
        outbox.Enqueue(user.OrgId, user.Email!, EmailTemplates.AccountSetup(await OrgDisplayNameAsync(db, user.OrgId, ct), setup.Link!, setup.ExpiresAt!.Value));
        audit.Record(AuditActions.TwoFactorResetByAdmin, "user", user.Id.ToString(), new { setupLinkId = setup.InviteId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    // ---- invites ---------------------------------------------------------------------------------

    private static async Task<IResult> ListInvitesAsync(AppDbContext db, ITenantContext tenant, IClock clock, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var invites = await db.UserInvites.AsNoTracking()
            .Where(i => i.OrgId == tenant.OrgId && i.UserId == null && i.UsedAt == null && i.RevokedAt == null && i.ExpiresAt > now)
            .OrderByDescending(i => i.CreatedAt).ToListAsync(ct);
        return TypedResults.Ok(invites.Select(i => new InviteSummary(i.Id, i.Email, i.DisplayName, i.Role, i.CreatedAt, i.ExpiresAt)).ToList());
    }

    private static async Task<IResult> CreateInviteAsync(InviteRequest req, InviteService invites, HttpContext http, IClock clock, CancellationToken ct)
    {
        if (req.Role == Roles.Admin && StepUpMissing(http, clock) is { } stepUp) return stepUp;
        var result = await invites.CreateAsync(req.Email, req.Role, req.DisplayName, ct);
        return result.Error is { } error ? Invalid("email", error) : TypedResults.Ok(new InviteCreated(result.InviteId!.Value, result.ExpiresAt!.Value));
    }

    private static async Task<IResult> RevokeInviteAsync(Guid id, AppDbContext db, ITenantContext tenant, IClock clock, AuditLog audit, CancellationToken ct)
    {
        var invite = await db.UserInvites.SingleOrDefaultAsync(i => i.Id == id && i.OrgId == tenant.OrgId, ct);
        if (invite is null || invite.UsedAt is not null) return TypedResults.NotFound();
        invite.RevokedAt ??= clock.UtcNow;
        audit.Record(AuditActions.InviteRevoked, "invite", invite.Id.ToString());
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    // ---- organization ----------------------------------------------------------------------------

    private static async Task<IResult> GetOrganizationAsync(AppDbContext db, ITenantContext tenant, CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == tenant.OrgId, ct);
        return TypedResults.Ok(new OrganizationResponse(org.Id, org.Name, org.Slug, OrgSettings.FromJson(org.SettingsJson)));
    }

    private static async Task<IResult> UpdateOrganizationAsync(OrganizationRequest req, AppDbContext db, ITenantContext tenant, AuditLog audit, CancellationToken ct)
    {
        var org = await db.Organizations.SingleAsync(o => o.Id == tenant.OrgId, ct);
        var before = OrgSettings.FromJson(org.SettingsJson);
        // The file lifecycle is changed only on Admin → Storage (it can remove file bytes, so it needs step-up there), and
        // the post image design only on Admin → Social (ADR 0025): a stale copy sent back from this page must not undo it.
        var settings = req.Settings with { FileLifecycle = before.FileLifecycle, SocialCard = before.SocialCard };
        var errors = new Dictionary<string, string>(settings.Validate());
        // Job IDs say whose job it is: the group's prefix may not be a company's (ADR 0026).
        if (!errors.ContainsKey("jobCodePrefix") && (await db.Companies.AnyAsync(c => c.JobCodePrefix == settings.JobCodePrefix, ct)
                || await db.Jobs.AnyAsync(j => j.CodePrefix == settings.JobCodePrefix && j.CompanyId != null, ct)))
            errors["jobCodePrefix"] = "A company uses this prefix, or has Job IDs with it. Choose another.";
        if (errors.Count > 0)
            return TypedResults.ValidationProblem(errors.ToDictionary(e => "settings." + e.Key, e => new[] { e.Value }));
        org.Name = req.Name.Trim();
        org.SettingsJson = settings.ToJson();
        audit.Record(AuditActions.OrganizationSettingsChanged, "organization", org.Id.ToString(), new { before = before.ToJson(), after = org.SettingsJson });
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    // ---- audit -----------------------------------------------------------------------------------

    private static IQueryable<AuditEntry> FilterAudit(AppDbContext db, Guid orgId, string? action, Guid? userId, DateTimeOffset? from, DateTimeOffset? to)
    {
        var q = db.AuditLog.AsNoTracking().Where(a => a.OrgId == orgId);
        if (!string.IsNullOrWhiteSpace(action)) q = q.Where(a => a.Action.StartsWith(action));
        if (userId is { } uid) q = q.Where(a => a.UserId == uid);
        if (from is { } f) q = q.Where(a => a.At >= f);
        if (to is { } t) q = q.Where(a => a.At < t);
        return q;
    }

    private static async Task<IResult> ListAuditAsync(AppDbContext db, ITenantContext tenant, string? action, Guid? userId,
        DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset? before, int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 50, 1, 200);
        var q = FilterAudit(db, tenant.OrgId, action, userId, from, to);
        if (before is { } b) q = q.Where(a => a.At < b);
        var rows = await q.OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(take + 1).ToListAsync(ct);
        var page = rows.Take(take).Select(ToRow).ToList();
        return TypedResults.Ok(new AuditPage(page, rows.Count > take ? page[^1].At : null));
    }

    private static async Task<IResult> ExportAuditAsync(AppDbContext db, ITenantContext tenant, AuditLog audit, string? action, Guid? userId,
        DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        const int max = 50_000;
        var rows = await FilterAudit(db, tenant.OrgId, action, userId, from, to).OrderByDescending(a => a.At).Take(max).ToListAsync(ct);
        var sb = new StringBuilder("at,action,user_id,entity_type,entity_id,ip,details\n");
        foreach (var r in rows)
            sb.AppendJoin(',', new[] { r.At.ToString("O", CultureInfo.InvariantCulture), r.Action, r.UserId?.ToString(), r.EntityType, r.EntityId, r.Ip, r.DetailsJson }
                .Select(Csv.Cell)).Append('\n');
        await audit.RecordNowAsync("audit.exported", details: new { rows = rows.Count }, ct: ct);
        return TypedResults.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", $"audit-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
    }

    /// <summary>Granting Admin creates access that outlives a stolen session: it needs step-up (review L4).</summary>
    internal static IResult? StepUpMissing(HttpContext http, IClock clock) =>
        SessionBinding.Current(http)?.HasStepUpAt(clock.UtcNow) == true ? null
            : Problem(StatusCodes.Status403Forbidden, "step_up_required", "Confirm your password and authenticator code to continue.");

    private static AuditRow ToRow(AuditEntry a) => new(a.Id, a.At, a.Action, a.UserId, a.EntityType, a.EntityId, a.Ip, a.DetailsJson);

    // ---- contracts -------------------------------------------------------------------------------

    public sealed record UserSummary(Guid Id, string Email, string DisplayName, string Role, bool IsActive, bool MfaEnrolled,
        bool IsLockedOut, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt);
    public sealed record RoleRequest(string Role);
    public sealed record InviteRequest(string Email, string Role, string? DisplayName);
    public sealed record InviteCreated(Guid Id, DateTimeOffset ExpiresAt);
    public sealed record InviteSummary(Guid Id, string Email, string? DisplayName, string Role, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);
    public sealed record OrganizationResponse(Guid Id, string Name, string Slug, OrgSettings Settings);
    public sealed record OrganizationRequest(string Name, OrgSettings Settings);
    public sealed record AuditRow(Guid Id, DateTimeOffset At, string Action, Guid? UserId, string? EntityType, string? EntityId, string? Ip, string? Details);
    public sealed record AuditPage(IReadOnlyList<AuditRow> Items, DateTimeOffset? NextBefore);

    public sealed class RoleValidator : AbstractValidator<RoleRequest>
    {
        public RoleValidator() => RuleFor(x => x.Role).Must(Roles.IsValid).WithMessage("Unknown role.");
    }
    public sealed class InviteValidator : AbstractValidator<InviteRequest>
    {
        public InviteValidator()
        {
            RuleFor(x => x.Email).ValidEmail();
            RuleFor(x => x.Role).Must(Roles.IsValid).WithMessage("Unknown role.");
            RuleFor(x => x.DisplayName).MaximumLength(120);
        }
    }
    public sealed class OrganizationValidator : AbstractValidator<OrganizationRequest>
    {
        public OrganizationValidator() { RuleFor(x => x.Name).NotEmpty().MaximumLength(200); RuleFor(x => x.Settings).NotNull(); }
    }
}

/// <summary>Deactivate/activate with the last-admin guard.</summary>
public sealed class UserAdmin(UserDirectory directory, UserManager<AppUser> users, SessionService sessions, ICurrentRequest current, AuditLog audit, AppDbContext db)
{
    public async Task<IResult> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (!active && id == current.UserId)
            return Problem(StatusCodes.Status409Conflict, "self", "You cannot deactivate your own account.");
        var user = await directory.FindAsync(id, ct);
        if (user is null) return TypedResults.NotFound();
        if (user.IsActive == active) return TypedResults.NoContent();
        if (!active && await directory.RoleOfAsync(user) == Roles.Admin && await directory.CountActiveAdminsAsync(ct) <= 1)
            return Problem(StatusCodes.Status409Conflict, "last_admin", "The organization must keep at least one active administrator.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        user.IsActive = active;
        await users.UpdateSecurityStampAsync(user); // also saves IsActive
        if (!active)
        {
            await sessions.RevokeAllAsync(user.Id, keep: null, "deactivated", ct);
            await JobAccessCleanup.RevokeForUserAsync(db, audit, user.Id, "deactivated", ct);
        }
        audit.Record(active ? AuditActions.UserActivated : AuditActions.UserDeactivated, "user", user.Id.ToString());
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }
}
