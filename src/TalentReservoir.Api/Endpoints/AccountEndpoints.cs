using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>Profile and security page (doc 06 §5). 🔒 rows need step-up re-authentication.</summary>
public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var account = app.MapGroup("/api/account").WithTags("Account").RequireAuthorization(Policies.SignedIn);

        account.MapGet("", GetAsync).Produces<AccountResponse>().WithName("GetAccount");
        account.MapPut("/profile", UpdateProfileAsync).Validate<ProfileRequest>().WithName("UpdateProfile");
        account.MapPost("/email", RequestEmailChangeAsync).RequireAuthorization(Policies.StepUp).Validate<EmailChangeRequest>().WithName("RequestEmailChange");
        account.MapPost("/password", ChangePasswordAsync).RequireAuthorization(Policies.StepUp).Validate<ChangePasswordRequest>().WithName("ChangePassword");
        account.MapPost("/authenticator/start", StartReenrolAsync).RequireAuthorization(Policies.StepUp).Produces<AuthenticatorSetup.SetupResponse>().WithName("StartAuthenticatorChange");
        account.MapPost("/authenticator/confirm", ConfirmReenrolAsync).RequireAuthorization(Policies.StepUp)
            .RequireRateLimiting(AuthSetup.AuthRateLimit).Validate<AuthEndpoints.CodeRequest>().Produces<AuthEndpoints.RecoveryCodesResponse>().WithName("ConfirmAuthenticatorChange");
        account.MapPost("/recovery-codes", RegenerateRecoveryCodesAsync).RequireAuthorization(Policies.StepUp).Produces<AuthEndpoints.RecoveryCodesResponse>().WithName("RegenerateRecoveryCodes");
        account.MapGet("/sessions", ListSessionsAsync).Produces<List<SessionInfo>>().WithName("ListSessions");
        account.MapDelete("/sessions/{id:guid}", RevokeSessionAsync).WithName("RevokeSession");
        account.MapPost("/sessions/revoke-others", RevokeOtherSessionsAsync).Produces<RevokedCount>().WithName("RevokeOtherSessions");
        return app;
    }

    private static async Task<IResult> GetAsync(ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        var org = await db.Organizations.FindAsync([user.OrgId], ct);
        return TypedResults.Ok(new AccountResponse(user.Email!, user.DisplayName, user.PhoneNumber,
            user.TimeZone ?? OrgSettings.FromJson(org?.SettingsJson).DefaultTimeZone,
            await users.CountRecoveryCodesAsync(user)));
    }

    private static async Task<IResult> UpdateProfileAsync(ProfileRequest req, ClaimsPrincipal principal, UserManager<AppUser> users,
        SignInManager<AppUser> signIn, AuditLog audit)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        user.DisplayName = req.DisplayName.Trim();
        user.PhoneNumber = string.IsNullOrWhiteSpace(req.Phone) ? null : req.Phone.Trim();
        user.TimeZone = req.TimeZone;
        audit.Record(AuditActions.ProfileUpdated, "user", user.Id.ToString());
        var result = await users.UpdateAsync(user); // saves the audit row too
        if (!result.Succeeded) return Invalid(result, "profile");
        await signIn.RefreshSignInAsync(user); // display name claim
        return TypedResults.NoContent();
    }

    private static async Task<IResult> RequestEmailChangeAsync(EmailChangeRequest req, ClaimsPrincipal principal, UserManager<AppUser> users,
        AppDbContext db, AccountTokens tokens, EmailOutbox outbox, LinkBuilder links, AuditLog audit, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        if (string.Equals(user.Email, req.NewEmail, StringComparison.OrdinalIgnoreCase))
            return Invalid("newEmail", "This is already your email address.");
        if (await users.FindByEmailAsync(req.NewEmail) is not null)
            return Invalid("newEmail", "Another account already uses this address.");

        var org = await OrgDisplayNameAsync(db, user.OrgId, ct);
        var confirmToken = await users.GenerateChangeEmailTokenAsync(user, req.NewEmail);
        var lockToken = await tokens.CreateLockTokenAsync(user, LockPurposes.EmailChange);
        outbox.Enqueue(user.OrgId, req.NewEmail, EmailTemplates.EmailChangeConfirm(org, links.EmailConfirm(user.Id, req.NewEmail, confirmToken)));
        outbox.Enqueue(user.OrgId, user.Email!, EmailTemplates.EmailChangeNotice(org, req.NewEmail, links.LockAccount(user.Id, lockToken)));
        audit.Record(AuditActions.EmailChangeRequested, "user", user.Id.ToString(), new { newDomain = req.NewEmail.Split('@').Last() });
        await db.SaveChangesAsync(ct);
        return TypedResults.Accepted((string?)null);
    }

    private static async Task<IResult> ChangePasswordAsync(ChangePasswordRequest req, ClaimsPrincipal principal, UserManager<AppUser> users,
        SignInManager<AppUser> signIn, SessionService sessions, ICurrentRequest current, AppDbContext db, AccountTokens tokens,
        EmailOutbox outbox, LinkBuilder links, AuditLog audit, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        var result = await users.ChangePasswordAsync(user, req.CurrentPassword, req.NewPassword); // rotates the stamp
        if (!result.Succeeded)
        {
            if (result.Errors.Any(e => e.Code == "PasswordMismatch"))
            {
                await users.AccessFailedAsync(user);
                return Invalid("currentPassword", "The current password is not correct.");
            }
            return Invalid(result, "newPassword");
        }
        await sessions.RevokeAllAsync(user.Id, current.SessionId, "password_changed", ct);
        await signIn.RefreshSignInAsync(user);
        var lockToken = await tokens.CreateLockTokenAsync(user, LockPurposes.PasswordChange);
        outbox.Enqueue(user.OrgId, user.Email!, EmailTemplates.PasswordChanged(await OrgDisplayNameAsync(db, user.OrgId, ct), links.LockAccount(user.Id, lockToken)));
        audit.Record(AuditActions.PasswordChanged, "user", user.Id.ToString());
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> StartReenrolAsync(ClaimsPrincipal principal, UserManager<AppUser> users, AccountTokens tokens)
    {
        var user = await users.GetUserAsync(principal);
        return user is null ? TypedResults.Unauthorized() : TypedResults.Ok(await AuthenticatorSetup.StartAsync(user, tokens));
    }

    private static async Task<IResult> ConfirmReenrolAsync(AuthEndpoints.CodeRequest req, ClaimsPrincipal principal, UserManager<AppUser> users,
        SignInManager<AppUser> signIn, IUserStore<AppUser> store, AccountTokens tokens, IClock clock, AuditLog audit, AppDbContext db,
        SessionService sessions, ICurrentRequest current, EmailOutbox outbox, LinkBuilder links, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        var codes = await AuthenticatorSetup.ConfirmAsync(user, req.Code, users, store, tokens, clock);
        if (codes is null)
        {
            await users.AccessFailedAsync(user);
            return Problem(StatusCodes.Status400BadRequest, "invalid_code", "That code is not valid. Check the time on your phone and try again.");
        }
        var passkeys = await users.RemoveAllPasskeysAsync(user); // a new second factor replaces every old one (ADR 0021)
        // Review L7: other sessions end at once (not only at the next stamp check) and the user is told.
        await sessions.RevokeAllAsync(user.Id, current.SessionId, "authenticator_changed", ct);
        var lockToken = await tokens.CreateLockTokenAsync(user, LockPurposes.AuthenticatorChange);
        outbox.Enqueue(user.OrgId, user.Email!, EmailTemplates.AuthenticatorChanged(await OrgDisplayNameAsync(db, user.OrgId, ct), links.LockAccount(user.Id, lockToken)));
        audit.Record(AuditActions.TwoFactorReenrolled, "user", user.Id.ToString(), new { passkeysRemoved = passkeys });
        await db.SaveChangesAsync(ct);
        await signIn.RefreshSignInAsync(user);
        return TypedResults.Ok(new AuthEndpoints.RecoveryCodesResponse(codes));
    }

    private static async Task<IResult> RegenerateRecoveryCodesAsync(ClaimsPrincipal principal, UserManager<AppUser> users, AuditLog audit, AppDbContext db)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))?.ToList() ?? [];
        audit.Record(AuditActions.RecoveryCodesRegenerated, "user", user.Id.ToString());
        await db.SaveChangesAsync();
        return TypedResults.Ok(new AuthEndpoints.RecoveryCodesResponse(codes));
    }

    private static async Task<IResult> ListSessionsAsync(ICurrentRequest current, SessionService sessions, CancellationToken ct)
    {
        if (current.UserId is not { } uid) return TypedResults.Unauthorized();
        var list = await sessions.ListActiveAsync(uid, ct);
        return TypedResults.Ok(list.Select(s => new SessionInfo(s.Id, s.CreatedAt, s.LastSeenAt, s.Ip, s.UserAgent, s.Id == current.SessionId)).ToList());
    }

    private static async Task<IResult> RevokeSessionAsync(Guid id, ICurrentRequest current, SessionService sessions, AuditLog audit,
        SignInManager<AppUser> signIn, CancellationToken ct)
    {
        if (current.UserId is not { } uid) return TypedResults.Unauthorized();
        if (!await sessions.RevokeAsync(uid, id, "revoked_by_user", ct)) return TypedResults.NotFound();
        await audit.RecordNowAsync(AuditActions.SessionRevoked, "session", id.ToString(), ct: ct);
        if (id == current.SessionId) await signIn.SignOutAsync();
        return TypedResults.NoContent();
    }

    private static async Task<IResult> RevokeOtherSessionsAsync(ICurrentRequest current, SessionService sessions, AuditLog audit, CancellationToken ct)
    {
        if (current.UserId is not { } uid || current.SessionId is not { } sid) return TypedResults.Unauthorized();
        var count = await sessions.RevokeAllAsync(uid, sid, "revoked_others_by_user", ct);
        await audit.RecordNowAsync(AuditActions.OtherSessionsRevoked, "user", uid.ToString(), new { count }, ct: ct);
        return TypedResults.Ok(new RevokedCount(count));
    }

    public sealed record AccountResponse(string Email, string DisplayName, string? Phone, string TimeZone, int RecoveryCodesLeft);
    public sealed record ProfileRequest(string DisplayName, string? Phone, string? TimeZone);
    public sealed record EmailChangeRequest(string NewEmail);
    public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
    public sealed record SessionInfo(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, string? Ip, string? UserAgent, bool Current);
    public sealed record RevokedCount(int Count);

    public sealed class ProfileValidator : AbstractValidator<ProfileRequest>
    {
        public ProfileValidator()
        {
            RuleFor(x => x.DisplayName).NotEmpty().MaximumLength(120);
            RuleFor(x => x.Phone).MaximumLength(32).Matches(@"^\+?[0-9 ()\-]{4,32}$").When(x => !string.IsNullOrWhiteSpace(x.Phone))
                .WithMessage("Use digits, spaces and an optional leading +.");
            RuleFor(x => x.TimeZone).Must(tz => tz is null || OrgSettings.IsKnownTimeZone(tz)).WithMessage("Unknown time zone.");
        }
    }
    public sealed class EmailChangeValidator : AbstractValidator<EmailChangeRequest>
    {
        public EmailChangeValidator() => RuleFor(x => x.NewEmail).ValidEmail();
    }
    public sealed class ChangePasswordValidator : AbstractValidator<ChangePasswordRequest>
    {
        public ChangePasswordValidator() { RuleFor(x => x.CurrentPassword).PasswordInput(); RuleFor(x => x.NewPassword).PasswordInput(); }
    }
}
