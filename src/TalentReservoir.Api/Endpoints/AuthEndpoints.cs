using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>Sign-in, enrolment and link flows (doc 06 §1–5).</summary>
public static class AuthEndpoints
{
    // One answer for unknown account, wrong password, locked and deactivated (review L1, doc 06 §2).
    private const string GenericLoginError = "Invalid email or password. After 5 failed attempts the account is locked for 15 minutes.";
    private const string GenericCodeError = "That code is not valid. After 5 failed attempts the account is locked for 15 minutes.";
    private const string SetupRequired = "Two-factor sign-in is not set up for this account. Ask an administrator to send you a setup link.";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/antiforgery", (HttpContext ctx, IAntiforgery af) =>
                TypedResults.Ok(new AntiforgeryToken(af.GetAndStoreTokens(ctx).RequestToken!, RequestHardening.AntiforgeryHeader)))
            .AllowAnonymous().WithTags("Auth").WithName("GetAntiforgeryToken")
            .WithSummary("Antiforgery token for the X-XSRF-TOKEN header. Fetch again after signing in or out.");

        var auth = app.MapGroup("/api/auth").WithTags("Auth");
        var anon = auth.MapGroup("").AllowAnonymous().RequireRateLimiting(AuthSetup.AuthRateLimit);

        anon.MapPost("/login", LoginAsync).Validate<LoginRequest>().Produces<LoginResponse>().WithName("Login");
        anon.MapPost("/login/2fa", SecondFactorAsync).Validate<SecondFactorRequest>().Produces<LoginResponse>().WithName("LoginSecondFactor");
        anon.MapPost("/invites/inspect", InspectInviteAsync).Validate<TokenRequest>().Produces<InviteInfo>().WithName("InspectInvite");
        anon.MapPost("/invites/accept", AcceptInviteAsync).Validate<AcceptInviteRequest>().Produces<LoginResponse>().WithName("AcceptInvite");
        anon.MapPost("/password/forgot", ForgotPasswordAsync).Validate<ForgotPasswordRequest>().WithName("ForgotPassword");
        anon.MapPost("/password/reset", ResetPasswordAsync).Validate<ResetPasswordRequest>().WithName("ResetPassword");
        anon.MapPost("/email/confirm", ConfirmEmailChangeAsync).Validate<ConfirmEmailRequest>().WithName("ConfirmEmailChange");
        anon.MapPost("/lock", LockAccountAsync).Validate<LockAccountRequest>().WithName("LockAccount");

        auth.MapPost("/logout", LogoutAsync).RequireAuthorization(Policies.Enrolling).WithName("Logout");
        auth.MapGet("/me", MeAsync).RequireAuthorization(Policies.Enrolling).Produces<MeResponse>().WithName("GetMe");
        auth.MapPost("/enrol/start", StartEnrolmentAsync).RequireAuthorization(Policies.Enrolling).Produces<AuthenticatorSetup.SetupResponse>().WithName("StartEnrolment");
        auth.MapPost("/enrol/confirm", ConfirmEnrolmentAsync).RequireAuthorization(Policies.Enrolling)
            .RequireRateLimiting(AuthSetup.AuthRateLimit).Validate<CodeRequest>().Produces<RecoveryCodesResponse>().WithName("ConfirmEnrolment");
        auth.MapPost("/step-up", StepUpAsync).RequireAuthorization(Policies.SignedIn)
            .RequireRateLimiting(AuthSetup.AuthRateLimit).Validate<StepUpRequest>().Produces<StepUpResponse>().WithName("StepUp");
        return app;
    }

    // ---- sign-in -------------------------------------------------------------------------------

    private static async Task<IResult> LoginAsync(LoginRequest req, UserManager<AppUser> users, SignInManager<AppUser> signIn,
        IPasswordHasher<AppUser> hasher, AuditLog audit)
    {
        var user = await users.FindByEmailAsync(req.Email);
        if (user is null)
        {
            // Same cost as a real check, so response time does not reveal which emails exist.
            hasher.VerifyHashedPassword(new AppUser(), DummyHash.Value, req.Password);
            await audit.RecordNowAsync(AuditActions.LoginFailed, details: new { reason = "unknown_account" });
            return Problem(StatusCodes.Status401Unauthorized, "invalid_credentials", GenericLoginError);
        }

        // A password alone never opens a session for an account without an authenticator (review M3):
        // such accounts (invite not finished, or 2FA reset by an admin) need a setup link.
        var result = user.TwoFactorEnabled
            ? await signIn.PasswordSignInAsync(user, req.Password, isPersistent: false, lockoutOnFailure: true)
            : await signIn.CheckPasswordSignInAsync(user, req.Password, lockoutOnFailure: true);
        if (result.RequiresTwoFactor)
            return TypedResults.Ok(new LoginResponse(LoginStatus.TwoFactorRequired));
        if (result.Succeeded)
        {
            await signIn.SignOutAsync(); // in case Identity signed in anyway
            await audit.RecordNowAsync(AuditActions.LoginFailed, "user", user.Id.ToString(), new { reason = "setup_required" }, user.Id, user.OrgId);
            return Problem(StatusCodes.Status403Forbidden, "setup_link_required", SetupRequired);
        }
        if (result.IsLockedOut || result.IsNotAllowed)
            hasher.VerifyHashedPassword(new AppUser(), DummyHash.Value, req.Password); // Identity answered before hashing
        await audit.RecordNowAsync(result.IsLockedOut ? AuditActions.LoginLockedOut : AuditActions.LoginFailed, "user", user.Id.ToString(),
            new { reason = result.IsLockedOut ? "locked_out" : result.IsNotAllowed ? "not_allowed" : "bad_password" }, user.Id, user.OrgId);
        return Problem(StatusCodes.Status401Unauthorized, "invalid_credentials", GenericLoginError);
    }

    private static async Task<IResult> SecondFactorAsync(SecondFactorRequest req, SignInManager<AppUser> signIn, AuditLog audit)
    {
        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null)
            return Problem(StatusCodes.Status401Unauthorized, "two_factor_expired", "Sign in again.");

        var useRecovery = !string.IsNullOrWhiteSpace(req.RecoveryCode);
        // Identity's recovery-code sign-in skips the lockout and "can sign in" checks (review M1): do them here,
        // for both paths, before any code is looked at.
        if (!await signIn.CanSignInAsync(user) || await signIn.UserManager.IsLockedOutAsync(user))
        {
            await audit.RecordNowAsync(AuditActions.LoginLockedOut, "user", user.Id.ToString(), new { stage = "second_factor" }, user.Id, user.OrgId);
            return Problem(StatusCodes.Status401Unauthorized, "invalid_code", GenericCodeError);
        }
        var result = useRecovery
            ? await signIn.TwoFactorRecoveryCodeSignInAsync(req.RecoveryCode!)
            : await signIn.TwoFactorAuthenticatorSignInAsync(Normalize(req.Code), isPersistent: false, rememberClient: false);

        if (result.Succeeded)
        {
            if (useRecovery)
            {
                // Identity does not count a recovery-code failure toward lockout; a success resets nothing either.
                audit.Record(AuditActions.RecoveryCodeUsed, "user", user.Id.ToString(), userId: user.Id, orgId: user.OrgId);
            }
            await audit.RecordNowAsync(AuditActions.TwoFactorSucceeded, "user", user.Id.ToString(),
                new { method = useRecovery ? "recovery_code" : "totp" }, user.Id, user.OrgId);
            return TypedResults.Ok(new LoginResponse(LoginStatus.SignedIn));
        }
        if (useRecovery)
            await signIn.UserManager.AccessFailedAsync(user); // count recovery-code guessing toward lockout too
        var lockedNow = result.IsLockedOut || await signIn.UserManager.IsLockedOutAsync(user);
        await audit.RecordNowAsync(lockedNow ? AuditActions.LoginLockedOut : AuditActions.TwoFactorFailed, "user", user.Id.ToString(),
            new { method = useRecovery ? "recovery_code" : "totp" }, user.Id, user.OrgId);
        return Problem(StatusCodes.Status401Unauthorized, "invalid_code", GenericCodeError);
    }

    private static async Task<IResult> LogoutAsync(HttpContext ctx, SignInManager<AppUser> signIn, SessionService sessions, AuditLog audit, ICurrentRequest current)
    {
        if (current.SessionId is { } sid && current.UserId is { } uid)
            await sessions.RevokeAsync(uid, sid, "logout");
        await audit.RecordNowAsync(AuditActions.Logout, "user", current.UserId?.ToString());
        await signIn.SignOutAsync();
        return TypedResults.NoContent();
    }

    private static async Task<IResult> MeAsync(ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, HttpContext http, IClock clock, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == user.OrgId, ct);
        var settings = OrgSettings.FromJson(org.SettingsJson);
        var role = (await users.GetRolesAsync(user)).FirstOrDefault() ?? "";
        var session = SessionBinding.Current(http);
        return TypedResults.Ok(new MeResponse(
            user.Id, user.Email!, user.DisplayName, role, user.TwoFactorEnabled,
            session?.HasStepUpAt(clock.UtcNow) == true ? session.StepUpAt!.Value + UserSession.StepUpLifetime : null,
            user.TimeZone ?? settings.DefaultTimeZone,
            new OrgInfo(org.Id, string.IsNullOrWhiteSpace(settings.Branding.DisplayName) ? org.Name : settings.Branding.DisplayName)));
    }

    // ---- invites & enrolment --------------------------------------------------------------------

    private static async Task<IResult> InspectInviteAsync(TokenRequest req, AppDbContext db, IClock clock, CancellationToken ct)
    {
        var invite = await FindInviteAsync(db, req.Token, clock, ct);
        if (invite is null)
            return Problem(StatusCodes.Status404NotFound, "invite_invalid", "This invitation link is invalid, used or expired. Ask an administrator for a new one.");
        return TypedResults.Ok(new InviteInfo(invite.Email, invite.DisplayName, await OrgDisplayNameAsync(db, invite.OrgId, ct), invite.IsAccountSetup));
    }

    private static async Task<IResult> AcceptInviteAsync(AcceptInviteRequest req, AppDbContext db, UserManager<AppUser> users,
        SignInManager<AppUser> signIn, SessionService sessions, IClock clock, IIdGenerator ids, AuditLog audit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var invite = await FindInviteAsync(db, req.Token, clock, ct);
        if (invite is null)
            return Problem(StatusCodes.Status404NotFound, "invite_invalid", "This invitation link is invalid, used or expired. Ask an administrator for a new one.");
        if (invite.IsAccountSetup)
        {
            var result = await CompleteAccountSetupAsync(invite, req, users, sessions, clock, audit, db, ct);
            if (result is not null) return result;
            await tx.CommitAsync(ct);
            await signIn.SignInAsync((await users.FindByIdAsync(invite.UserId!.Value.ToString()))!, isPersistent: false);
            return TypedResults.Ok(new LoginResponse(LoginStatus.EnrolmentRequired));
        }

        var user = new AppUser
        {
            Id = ids.NewId(),
            OrgId = invite.OrgId,
            Email = invite.Email,
            UserName = invite.Email,
            EmailConfirmed = true, // the invite link proved the address
            DisplayName = (string.IsNullOrWhiteSpace(req.DisplayName) ? invite.DisplayName : req.DisplayName)?.Trim() ?? invite.Email,
            CreatedAt = clock.UtcNow,
        };
        var created = await users.CreateAsync(user, req.Password);
        if (!created.Succeeded)
            return created.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName")
                ? Problem(StatusCodes.Status409Conflict, "account_exists", "An account with this email already exists. Sign in instead.")
                : Invalid(created, "password");
        var role = await users.AddToRoleAsync(user, invite.Role);
        if (!role.Succeeded) throw new InvalidOperationException("Could not assign the invited role.");

        invite.UsedAt = clock.UtcNow;
        audit.Record(AuditActions.InviteAccepted, "user", user.Id.ToString(), new { inviteId = invite.Id, role = invite.Role }, user.Id, user.OrgId);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await signIn.SignInAsync(user, isPersistent: false); // enrolment comes next (policy Enrolling)
        return TypedResults.Ok(new LoginResponse(LoginStatus.EnrolmentRequired));
    }

    /// <summary>Existing user after an admin 2FA reset: new password, sessions ended, enrolment next. Null on success.</summary>
    private static async Task<IResult?> CompleteAccountSetupAsync(UserInvite invite, AcceptInviteRequest req, UserManager<AppUser> users,
        SessionService sessions, IClock clock, AuditLog audit, AppDbContext db, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(invite.UserId!.Value.ToString());
        if (user is not { IsActive: true } || user.TwoFactorEnabled)
            return Problem(StatusCodes.Status404NotFound, "invite_invalid", "This setup link is no longer valid. Ask an administrator for a new one.");
        if (await users.IsLockedOutAsync(user))
            return Problem(StatusCodes.Status403Forbidden, "account_locked", "This account is locked. Ask an administrator to unlock it.");
        var reset = await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), req.Password); // rotates the stamp
        if (!reset.Succeeded) return Invalid(reset, "password");
        if (!string.IsNullOrWhiteSpace(req.DisplayName)) user.DisplayName = req.DisplayName.Trim();
        await users.ResetAccessFailedCountAsync(user);
        await sessions.RevokeAllAsync(user.Id, keep: null, "account_setup", ct);
        invite.UsedAt = clock.UtcNow;
        audit.Record(AuditActions.InviteAccepted, "user", user.Id.ToString(), new { inviteId = invite.Id, accountSetup = true }, user.Id, user.OrgId);
        await db.SaveChangesAsync(ct);
        return null;
    }

    private static async Task<IResult> StartEnrolmentAsync(ClaimsPrincipal principal, UserManager<AppUser> users, AccountTokens tokens)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        if (user.TwoFactorEnabled)
            return Problem(StatusCodes.Status409Conflict, "already_enrolled", "Two-factor sign-in is already set up. Use Security → Authenticator app to change it.");
        return TypedResults.Ok(await AuthenticatorSetup.StartAsync(user, tokens));
    }

    private static async Task<IResult> ConfirmEnrolmentAsync(CodeRequest req, ClaimsPrincipal principal, UserManager<AppUser> users,
        SignInManager<AppUser> signIn, IUserStore<AppUser> store, AccountTokens tokens, IClock clock, AuditLog audit, AppDbContext db)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return TypedResults.Unauthorized();
        if (user.TwoFactorEnabled)
            return Problem(StatusCodes.Status409Conflict, "already_enrolled", "Two-factor sign-in is already set up.");

        var codes = await AuthenticatorSetup.ConfirmAsync(user, req.Code, users, store, tokens, clock);
        if (codes is null)
        {
            await users.AccessFailedAsync(user);
            return Problem(StatusCodes.Status400BadRequest, "invalid_code", "That code is not valid. Check the time on your phone and try again.");
        }
        audit.Record(AuditActions.TwoFactorEnrolled, "user", user.Id.ToString(), userId: user.Id, orgId: user.OrgId);
        await db.SaveChangesAsync();
        await signIn.RefreshSignInAsync(user); // same session, now with mfa_enrolled = 1
        return TypedResults.Ok(new RecoveryCodesResponse(codes));
    }

    private static async Task<IResult> StepUpAsync(StepUpRequest req, ClaimsPrincipal principal, UserManager<AppUser> users,
        SessionService sessions, ICurrentRequest current, AuditLog audit, IClock clock)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null || current.SessionId is not { } sid) return TypedResults.Unauthorized();
        if (await users.IsLockedOutAsync(user))
            return Problem(StatusCodes.Status423Locked, "locked_out", "Too many failed attempts. Try again in 15 minutes.");

        var ok = await users.CheckPasswordAsync(user, req.Password)
                 && await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, Normalize(req.Code));
        if (!ok)
        {
            await users.AccessFailedAsync(user);
            await audit.RecordNowAsync(AuditActions.StepUpFailed, "user", user.Id.ToString(), ct: CancellationToken.None);
            return Problem(StatusCodes.Status401Unauthorized, "invalid_credentials", "Password or code is not valid.");
        }
        await users.ResetAccessFailedCountAsync(user);
        await sessions.MarkSteppedUpAsync(sid);
        await audit.RecordNowAsync(AuditActions.StepUpSucceeded, "user", user.Id.ToString());
        return TypedResults.Ok(new StepUpResponse(clock.UtcNow + UserSession.StepUpLifetime));
    }

    // ---- password reset, email confirm, lock -----------------------------------------------------

    private static async Task<IResult> ForgotPasswordAsync(ForgotPasswordRequest req, UserManager<AppUser> users, AppDbContext db,
        EmailOutbox outbox, LinkBuilder links, AuditLog audit, IClock clock, CancellationToken ct)
    {
        var user = await users.FindByEmailAsync(req.Email);
        // One reset email per account per 5 minutes (no inbox flooding, review L1). Accounts without an
        // authenticator cannot reset (they need a setup link), so they get no email either.
        var cooldownStart = clock.UtcNow - TimeSpan.FromMinutes(5);
        if (user is { IsActive: true, TwoFactorEnabled: true }
            && !await db.SystemEmails.AnyAsync(e => e.ToAddress == user.Email && e.Kind == "password_reset" && e.CreatedAt > cooldownStart, ct))
        {
            var token = await users.GeneratePasswordResetTokenAsync(user);
            outbox.Enqueue(user.OrgId, user.Email!, EmailTemplates.PasswordReset(
                await OrgDisplayNameAsync(db, user.OrgId, ct), links.PasswordReset(user.Id, token)));
            audit.Record(AuditActions.PasswordResetRequested, "user", user.Id.ToString(), userId: user.Id, orgId: user.OrgId);
            await db.SaveChangesAsync(ct);
        }
        // Same answer whether or not the account exists.
        return TypedResults.Accepted((string?)null);
    }

    private static async Task<IResult> ResetPasswordAsync(ResetPasswordRequest req, UserManager<AppUser> users, AppDbContext db,
        SessionService sessions, AuditLog audit, CancellationToken ct)
    {
        const string badLink = "This reset link is invalid or expired. Request a new one.";
        var user = await users.FindByIdAsync(req.UserId.ToString());
        if (user is not { IsActive: true }
            || !await users.VerifyUserTokenAsync(user, users.Options.Tokens.PasswordResetTokenProvider, UserManager<AppUser>.ResetPasswordTokenPurpose, req.Token))
            return Problem(StatusCodes.Status400BadRequest, "reset_invalid", badLink);
        if (await users.IsLockedOutAsync(user))
            return Problem(StatusCodes.Status401Unauthorized, "invalid_code", GenericCodeError);
        // Doc 06 §5: a reset link alone is never enough. Without an authenticator there is nothing to
        // prove possession with, so those accounts need an admin-issued setup link (review M3).
        if (!user.TwoFactorEnabled)
            return Problem(StatusCodes.Status403Forbidden, "setup_link_required", SetupRequired);
        // Check the new password first so a rejected password does not use up a recovery code (review L6).
        foreach (var validator in users.PasswordValidators)
        {
            var check = await validator.ValidateAsync(users, user, req.Password);
            if (!check.Succeeded) return Invalid(check, "password");
        }

        {
            var secondFactor = !string.IsNullOrWhiteSpace(req.RecoveryCode)
                ? await users.RedeemTwoFactorRecoveryCodeAsync(user, req.RecoveryCode!) is { Succeeded: true }
                : await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, Normalize(req.Code));
            if (!secondFactor)
            {
                await users.AccessFailedAsync(user);
                await audit.RecordNowAsync(AuditActions.TwoFactorFailed, "user", user.Id.ToString(), new { flow = "password_reset" }, user.Id, user.OrgId, ct);
                return Problem(StatusCodes.Status401Unauthorized, "invalid_code", GenericCodeError);
            }
        }

        var reset = await users.ResetPasswordAsync(user, req.Token, req.Password); // rotates the stamp: the link is single-use
        if (!reset.Succeeded)
            return reset.Errors.Any(e => e.Code == "InvalidToken") ? Problem(StatusCodes.Status400BadRequest, "reset_invalid", badLink) : Invalid(reset, "password");
        await users.ResetAccessFailedCountAsync(user);
        var passkeys = await users.RemoveAllPasskeysAsync(user); // account recovery resets passkeys too (ADR 0021)
        await sessions.RevokeAllAsync(user.Id, keep: null, "password_reset", ct);
        await audit.RecordNowAsync(AuditActions.PasswordReset, "user", user.Id.ToString(), new { passkeysRemoved = passkeys }, user.Id, user.OrgId, ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ConfirmEmailChangeAsync(ConfirmEmailRequest req, HttpContext http, UserManager<AppUser> users,
        SignInManager<AppUser> signIn, SessionService sessions, AuditLog audit, AppDbContext db, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(req.UserId.ToString());
        if (user is not { IsActive: true })
            return Problem(StatusCodes.Status400BadRequest, "link_invalid", "This link is invalid or expired.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var oldEmail = user.Email;
        var changed = await users.ChangeEmailAsync(user, req.NewEmail, req.Token); // validates the token, rotates the stamp
        if (!changed.Succeeded)
            return changed.Errors.Any(e => e.Code is "DuplicateEmail")
                ? Problem(StatusCodes.Status409Conflict, "email_taken", "Another account already uses this address.")
                : Problem(StatusCodes.Status400BadRequest, "link_invalid", "This link is invalid or expired.");
        var renamed = await users.SetUserNameAsync(user, req.NewEmail);
        if (!renamed.Succeeded)
            return Problem(StatusCodes.Status409Conflict, "email_taken", "Another account already uses this address.");
        await tx.CommitAsync(ct);

        // Keep the browser that confirmed signed in if it is the same user; end every other session.
        var currentSid = http.User.Identity?.IsAuthenticated == true
                         && http.User.FindFirstValue(ClaimTypes.NameIdentifier) == user.Id.ToString()
            ? SessionBinding.CurrentId(http.User) : null;
        await sessions.RevokeAllAsync(user.Id, currentSid, "email_changed", ct);
        if (currentSid is not null) await signIn.RefreshSignInAsync(user);
        await audit.RecordNowAsync(AuditActions.EmailChanged, "user", user.Id.ToString(),
            new { oldDomain = oldEmail?.Split('@').LastOrDefault(), newDomain = req.NewEmail.Split('@').Last() }, user.Id, user.OrgId, ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> LockAccountAsync(LockAccountRequest req, UserManager<AppUser> users, AccountTokens tokens,
        SessionService sessions, AuditLog audit, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(req.UserId.ToString());
        if (user is null || !await tokens.RedeemLockTokenAsync(user, req.Token))
            return Problem(StatusCodes.Status400BadRequest, "link_invalid", "This link is invalid or expired. Contact your administrator.");

        await users.SetLockoutEnabledAsync(user, true);
        await users.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue); // until an administrator unlocks it
        var passkeys = await users.RemoveAllPasskeysAsync(user); // "this wasn't me": an intruder's passkey must not outlive the lock (ADR 0021)
        await users.UpdateSecurityStampAsync(user);
        await sessions.RevokeAllAsync(user.Id, keep: null, "locked_by_user", ct);
        await audit.RecordNowAsync(AuditActions.AccountLockedByUser, "user", user.Id.ToString(), new { passkeysRemoved = passkeys }, user.Id, user.OrgId, ct);
        return TypedResults.NoContent();
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static async Task<UserInvite?> FindInviteAsync(AppDbContext db, string token, IClock clock, CancellationToken ct)
    {
        var hash = SecureTokens.Hash(token);
        var invite = await db.UserInvites.SingleOrDefaultAsync(i => i.TokenHash == hash, ct);
        return invite is not null && invite.IsUsableAt(clock.UtcNow) ? invite : null;
    }

    internal static string Normalize(string? code) =>
        (code ?? "").Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);

    private static class DummyHash
    {
        public static readonly string Value = new PasswordHasher<AppUser>(
            Microsoft.Extensions.Options.Options.Create(new PasswordHasherOptions { IterationCount = 600_000 }))
            .HashPassword(new AppUser(), "dummy-password-for-timing-" + ProductInfo.Slug);
    }

    // ---- contracts -------------------------------------------------------------------------------

    public sealed record AntiforgeryToken(string Token, string HeaderName);
    public enum LoginStatus { SignedIn, TwoFactorRequired, EnrolmentRequired }
    public sealed record LoginResponse(LoginStatus Status);
    public sealed record LoginRequest(string Email, string Password);
    public sealed record SecondFactorRequest(string? Code, string? RecoveryCode);
    public sealed record TokenRequest(string Token);
    public sealed record InviteInfo(string Email, string? DisplayName, string OrganizationName, bool AccountSetup);
    public sealed record AcceptInviteRequest(string Token, string Password, string? DisplayName);
    public sealed record CodeRequest(string Code);
    public sealed record RecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);
    public sealed record StepUpRequest(string Password, string Code);
    public sealed record StepUpResponse(DateTimeOffset ValidUntil);
    public sealed record ForgotPasswordRequest(string Email);
    public sealed record ResetPasswordRequest(Guid UserId, string Token, string Password, string? Code, string? RecoveryCode);
    public sealed record ConfirmEmailRequest(Guid UserId, string NewEmail, string Token);
    public sealed record LockAccountRequest(Guid UserId, string Token);
    /// <summary>Colours, fonts and logos come from GET /api/branding.</summary>
    public sealed record OrgInfo(Guid Id, string DisplayName);
    public sealed record MeResponse(Guid Id, string Email, string DisplayName, string Role, bool MfaEnrolled,
        DateTimeOffset? StepUpValidUntil, string TimeZone, OrgInfo Organization);

    public sealed class LoginValidator : AbstractValidator<LoginRequest>
    {
        public LoginValidator() { RuleFor(x => x.Email).ValidEmail(); RuleFor(x => x.Password).PasswordInput(); }
    }
    public sealed class SecondFactorValidator : AbstractValidator<SecondFactorRequest>
    {
        public SecondFactorValidator()
        {
            RuleFor(x => x.Code).CodeInput();
            RuleFor(x => x.RecoveryCode).CodeInput();
            RuleFor(x => x).Must(x => !string.IsNullOrWhiteSpace(x.Code) || !string.IsNullOrWhiteSpace(x.RecoveryCode))
                .WithName("code").WithMessage("Enter a code.");
        }
    }
    public sealed class TokenValidator : AbstractValidator<TokenRequest>
    {
        public TokenValidator() => RuleFor(x => x.Token).TokenInput();
    }
    public sealed class AcceptInviteValidator : AbstractValidator<AcceptInviteRequest>
    {
        public AcceptInviteValidator()
        {
            RuleFor(x => x.Token).TokenInput();
            RuleFor(x => x.Password).PasswordInput();
            RuleFor(x => x.DisplayName).MaximumLength(120);
        }
    }
    public sealed class CodeValidator : AbstractValidator<CodeRequest>
    {
        public CodeValidator() => RuleFor(x => x.Code).NotEmpty().MaximumLength(16);
    }
    public sealed class StepUpValidator : AbstractValidator<StepUpRequest>
    {
        public StepUpValidator() { RuleFor(x => x.Password).PasswordInput(); RuleFor(x => x.Code).NotEmpty().MaximumLength(16); }
    }
    public sealed class ForgotPasswordValidator : AbstractValidator<ForgotPasswordRequest>
    {
        public ForgotPasswordValidator() => RuleFor(x => x.Email).ValidEmail();
    }
    public sealed class ResetPasswordValidator : AbstractValidator<ResetPasswordRequest>
    {
        public ResetPasswordValidator()
        {
            RuleFor(x => x.UserId).NotEmpty();
            RuleFor(x => x.Token).TokenInput();
            RuleFor(x => x.Password).PasswordInput();
            RuleFor(x => x.Code).CodeInput();
            RuleFor(x => x.RecoveryCode).CodeInput();
        }
    }
    public sealed class ConfirmEmailValidator : AbstractValidator<ConfirmEmailRequest>
    {
        public ConfirmEmailValidator() { RuleFor(x => x.UserId).NotEmpty(); RuleFor(x => x.NewEmail).ValidEmail(); RuleFor(x => x.Token).TokenInput(); }
    }
    public sealed class LockAccountValidator : AbstractValidator<LockAccountRequest>
    {
        public LockAccountValidator() { RuleFor(x => x.UserId).NotEmpty(); RuleFor(x => x.Token).TokenInput(); }
    }
}

/// <summary>Shared by first enrolment and re-enrolment: the new key only replaces the old one once a code verifies.</summary>
public static class AuthenticatorSetup
{
    public sealed record SetupResponse(string Secret, string OtpAuthUri, string QrCodeDataUrl, DateTimeOffset ExpiresAt);

    internal static async Task<SetupResponse> StartAsync(AppUser user, AccountTokens tokens)
    {
        var secret = await tokens.CreatePendingAuthenticatorKeyAsync(user);
        var uri = Totp.ProvisioningUri(ProductInfo.Name, user.Email!, secret);
        return new SetupResponse(FormatSecret(secret), uri, QrCodes.SvgDataUrl(uri), DateTimeOffset.UtcNow + AccountTokens.PendingKeyLifetime);
    }

    /// <summary>Returns the new recovery codes, or null if the code does not match the pending key.</summary>
    internal static async Task<IReadOnlyList<string>?> ConfirmAsync(AppUser user, string code, UserManager<AppUser> users,
        IUserStore<AppUser> store, AccountTokens tokens, IClock clock)
    {
        var pending = await tokens.GetPendingAuthenticatorKeyAsync(user);
        if (pending is null || !Totp.Verify(pending, code, clock.UtcNow)) return null;
        // Through the store, so AppUserStore encrypts it (UserManager has no "set this key" method).
        await ((IUserAuthenticatorKeyStore<AppUser>)store).SetAuthenticatorKeyAsync(user, pending, CancellationToken.None);
        var saved = await users.UpdateAsync(user);
        if (!saved.Succeeded) throw new InvalidOperationException("Could not store the authenticator key.");
        await tokens.ClearPendingAuthenticatorKeyAsync(user);
        await users.SetTwoFactorEnabledAsync(user, true);
        await users.ResetAccessFailedCountAsync(user);
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))?.ToList() ?? [];
        await users.UpdateSecurityStampAsync(user);
        return codes;
    }

    private static string FormatSecret(string s) => string.Join(' ', s.Chunk(4).Select(c => new string(c)));
}
