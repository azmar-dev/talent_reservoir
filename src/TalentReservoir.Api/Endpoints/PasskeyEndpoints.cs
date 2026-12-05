using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using FluentValidation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using TalentReservoir.Api.Security;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Passkeys (ADR 0021): register and manage them on the security page, sign in with one alone, or use one as the
/// second step after the password. Identity's passkey handler does the WebAuthn verification; the ceremony state
/// lives in <see cref="PasskeyCeremony"/>.
/// </summary>
public static class PasskeyEndpoints
{
    public const int MaxPerUser = 10;
    public const int MaxNameLength = 60;
    private const int MaxBody = 64 * 1024;
    private const string Failed = "The passkey could not be used. Try again, or sign in with your password.";

    public static IEndpointRouteBuilder MapPasskeyEndpoints(this IEndpointRouteBuilder app)
    {
        var account = app.MapGroup("/api/account/passkeys").WithTags("Account").RequireAuthorization(Policies.SignedIn)
            .WithMetadata(new BodySizeLimit(MaxBody));
        account.MapGet("", ListAsync).Produces<List<PasskeyView>>().WithName("ListPasskeys");
        account.MapPost("/options", RegisterOptionsAsync).RequireAuthorization(Policies.StepUp).Produces<JsonElement>().WithName("PasskeyRegistrationOptions");
        account.MapPost("", RegisterAsync).RequireAuthorization(Policies.StepUp).Validate<RegisterRequest>()
            .Produces<PasskeyView>(StatusCodes.Status201Created).WithName("RegisterPasskey");
        account.MapPut("/{id}", RenameAsync).Validate<RenameRequest>().Produces<PasskeyView>().WithName("RenamePasskey");
        account.MapDelete("/{id}", RemoveAsync).RequireAuthorization(Policies.StepUp).Produces(StatusCodes.Status204NoContent).WithName("RemovePasskey");

        var anon = app.MapGroup("/api/auth").WithTags("Auth").AllowAnonymous().RequireRateLimiting(AuthSetup.AuthRateLimit)
            .WithMetadata(new BodySizeLimit(MaxBody));
        anon.MapPost("/passkey/options", SignInOptionsAsync).Produces<JsonElement>().WithName("PasskeySignInOptions");
        anon.MapPost("/passkey", SignInAsync).Validate<AnswerRequest>().Produces<AuthEndpoints.LoginResponse>().WithName("PasskeySignIn");
        anon.MapPost("/login/2fa/passkey/options", SecondStepOptionsAsync).Produces<JsonElement>().WithName("PasskeySecondStepOptions");
        anon.MapPost("/login/2fa/passkey", SecondStepAsync).Validate<AnswerRequest>().Produces<AuthEndpoints.LoginResponse>().WithName("PasskeySecondStep");
        return app;
    }

    // ---- contracts --------------------------------------------------------------------------------

    /// <param name="Id">The credential id, base64url.</param>
    public sealed record PasskeyView(string Id, string Name, DateTimeOffset CreatedAt, bool BackedUp);

    /// <param name="Credential">The JSON of <c>PublicKeyCredential</c> from <c>navigator.credentials.create()</c>.</param>
    public sealed record RegisterRequest(JsonElement Credential, string Name);

    public sealed record RenameRequest(string Name);

    /// <param name="Credential">The JSON of <c>PublicKeyCredential</c> from <c>navigator.credentials.get()</c>.</param>
    public sealed record AnswerRequest(JsonElement Credential);

    // ---- managing --------------------------------------------------------------------------------

    private static PasskeyView View(UserPasskeyInfo p) =>
        new(WebEncoders.Base64UrlEncode(p.CredentialId), p.Name ?? "Passkey", p.CreatedAt, p.IsBackedUp);

    private static IResult Unavailable() => Problem(StatusCodes.Status409Conflict, "passkeys_unavailable",
        "Passkeys need the app to be opened at a host name (for example https://cv.example.internal), not an IP address.");

    private static async Task<IResult> ListAsync(HttpContext http, UserManager<AppUser> users)
    {
        var user = await users.GetUserAsync(http.User);
        if (user is null) return TypedResults.Unauthorized();
        return TypedResults.Ok((await users.GetPasskeysAsync(user)).OrderBy(p => p.CreatedAt).Select(View).ToList());
    }

    private static async Task<IResult> RegisterOptionsAsync(HttpContext http, UserManager<AppUser> users, IPasskeyHandler<AppUser> handler,
        PasskeyCeremony ceremony, TalentReservoirSettings settings)
    {
        if (!PasskeyCeremony.Available(settings)) return Unavailable();
        var user = await users.GetUserAsync(http.User);
        if (user is null) return TypedResults.Unauthorized();
        if ((await users.GetPasskeysAsync(user)).Count >= MaxPerUser)
            return Problem(StatusCodes.Status422UnprocessableEntity, "too_many_passkeys", $"You can keep up to {MaxPerUser} passkeys. Remove one first.");
        var entity = new PasskeyUserEntity { Id = user.Id.ToString(), Name = user.Email!, DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email! : user.DisplayName };
        var options = await handler.MakeCreationOptionsAsync(entity, http);
        ceremony.Start(http, PasskeyCeremony.Register, user.Id, options.AttestationState);
        return TypedResults.Ok(JsonDocument.Parse(options.CreationOptionsJson).RootElement.Clone());
    }

    private static async Task<IResult> RegisterAsync(RegisterRequest req, HttpContext http, UserManager<AppUser> users, IPasskeyHandler<AppUser> handler,
        PasskeyCeremony ceremony, AccountTokens tokens, EmailOutbox outbox, LinkBuilder links, AuditLog audit, AppDbContext db, CancellationToken ct)
    {
        var user = await users.GetUserAsync(http.User);
        if (user is null) return TypedResults.Unauthorized();
        var state = ceremony.Take(http, PasskeyCeremony.Register, user.Id);
        if (state is null) return Problem(StatusCodes.Status400BadRequest, "passkey_expired", "That took too long. Add the passkey again.");
        var result = await handler.PerformAttestationAsync(new PasskeyAttestationContext
        {
            HttpContext = http, CredentialJson = req.Credential.GetRawText(), AttestationState = state,
        });
        if (!result.Succeeded || result.UserEntity.Id != user.Id.ToString())
            return Problem(StatusCodes.Status400BadRequest, "passkey_rejected", "The passkey could not be added. Try again.");
        if ((await users.GetPasskeysAsync(user)).Count >= MaxPerUser)
            return Problem(StatusCodes.Status422UnprocessableEntity, "too_many_passkeys", $"You can keep up to {MaxPerUser} passkeys. Remove one first.");

        var passkey = result.Passkey;
        passkey.Name = req.Name.Trim();
        // The passkey, its audit entry, lock link and notice commit together (review L4).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var saved = await users.AddOrUpdatePasskeyAsync(user, passkey);
        if (!saved.Succeeded) return Problem(StatusCodes.Status400BadRequest, "passkey_rejected", "The passkey could not be added. Try again.");
        var lockToken = await tokens.CreateLockTokenAsync(user, LockPurposes.PasskeyChange);
        outbox.Enqueue(user.OrgId, user.Email!, EmailTemplates.PasskeyAdded(await OrgDisplayNameAsync(db, user.OrgId, ct), passkey.Name, links.LockAccount(user.Id, lockToken)));
        audit.Record(AuditActions.PasskeyAdded, "user", user.Id.ToString(), new { backedUp = passkey.IsBackedUp });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        var view = View(passkey);
        return TypedResults.Created($"/api/account/passkeys/{view.Id}", view);
    }

    private static async Task<IResult> RenameAsync(string id, RenameRequest req, HttpContext http, UserManager<AppUser> users, AuditLog audit,
        AppDbContext db, CancellationToken ct)
    {
        var user = await users.GetUserAsync(http.User);
        if (user is null) return TypedResults.Unauthorized();
        if (Decode(id) is not { } credentialId || await users.GetPasskeyAsync(user, credentialId) is not { } passkey) return TypedResults.NotFound();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        passkey.Name = req.Name.Trim();
        var saved = await users.AddOrUpdatePasskeyAsync(user, passkey);
        if (!saved.Succeeded) return Problem(StatusCodes.Status400BadRequest, "passkey_rejected", "The passkey could not be renamed. Try again.");
        audit.Record(AuditActions.PasskeyRenamed, "user", user.Id.ToString()); // the name is the user's text: not recorded
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(View(passkey));
    }

    private static async Task<IResult> RemoveAsync(string id, HttpContext http, UserManager<AppUser> users, AccountTokens tokens, EmailOutbox outbox,
        LinkBuilder links, AuditLog audit, AppDbContext db, CancellationToken ct)
    {
        var user = await users.GetUserAsync(http.User);
        if (user is null) return TypedResults.Unauthorized();
        if (Decode(id) is not { } credentialId || await users.GetPasskeyAsync(user, credentialId) is not { } passkey) return TypedResults.NotFound();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var removed = await users.RemovePasskeyAsync(user, credentialId);
        if (!removed.Succeeded) return TypedResults.NotFound();
        var lockToken = await tokens.CreateLockTokenAsync(user, LockPurposes.PasskeyChange);
        outbox.Enqueue(user.OrgId, user.Email!, EmailTemplates.PasskeyRemoved(await OrgDisplayNameAsync(db, user.OrgId, ct), passkey.Name ?? "Passkey", links.LockAccount(user.Id, lockToken)));
        audit.Record(AuditActions.PasskeyRemoved, "user", user.Id.ToString());
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    private static byte[]? Decode(string id)
    {
        if (id.Length is 0 or > 1400) return null;
        try { return WebEncoders.Base64UrlDecode(id); }
        catch (FormatException) { return null; }
    }

    // ---- signing in ------------------------------------------------------------------------------

    private static async Task<IResult> SignInOptionsAsync(HttpContext http, IPasskeyHandler<AppUser> handler, PasskeyCeremony ceremony, TalentReservoirSettings settings)
    {
        if (!PasskeyCeremony.Available(settings)) return Unavailable();
        var options = await handler.MakeRequestOptionsAsync(null, http); // discoverable: the authenticator names the account
        ceremony.Start(http, PasskeyCeremony.SignIn, null, options.AssertionState);
        return TypedResults.Ok(JsonDocument.Parse(options.RequestOptionsJson).RootElement.Clone());
    }

    /// <summary>Passwordless: the passkey (with user verification) is both factors.</summary>
    private static async Task<IResult> SignInAsync(AnswerRequest req, HttpContext http, IPasskeyHandler<AppUser> handler, PasskeyCeremony ceremony,
        SignInManager<AppUser> signIn, AuditLog audit)
    {
        var state = ceremony.Take(http, PasskeyCeremony.SignIn);
        var result = state is null ? null : await handler.PerformAssertionAsync(new PasskeyAssertionContext
        {
            HttpContext = http, CredentialJson = req.Credential.GetRawText(), AssertionState = state,
        });
        if (result is not { Succeeded: true, User: { } user })
        {
            await audit.RecordNowAsync(AuditActions.LoginFailed, details: new { reason = state is null ? "passkey_expired" : "passkey_failed" });
            return Problem(StatusCodes.Status401Unauthorized, "passkey_failed", Failed);
        }
        // As for passwords: active, not locked out, and set up (an unfinished account needs its setup link).
        if (!user.TwoFactorEnabled || !await signIn.CanSignInAsync(user) || await signIn.UserManager.IsLockedOutAsync(user))
        {
            await audit.RecordNowAsync(AuditActions.LoginFailed, "user", user.Id.ToString(), new { reason = "passkey_not_allowed" }, user.Id, user.OrgId);
            return Problem(StatusCodes.Status401Unauthorized, "passkey_failed", Failed);
        }
        await signIn.UserManager.AddOrUpdatePasskeyAsync(user, result.Passkey); // sign count, backup state
        await signIn.SignInAsync(user, isPersistent: false, authenticationMethod: "passkey");
        await audit.RecordNowAsync(AuditActions.LoginSucceeded, "user", user.Id.ToString(), new { method = "passkey" }, user.Id, user.OrgId);
        return TypedResults.Ok(new AuthEndpoints.LoginResponse(AuthEndpoints.LoginStatus.SignedIn));
    }

    private static async Task<IResult> SecondStepOptionsAsync(HttpContext http, SignInManager<AppUser> signIn, IPasskeyHandler<AppUser> handler,
        PasskeyCeremony ceremony, TalentReservoirSettings settings)
    {
        if (!PasskeyCeremony.Available(settings)) return Unavailable();
        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null) return Problem(StatusCodes.Status401Unauthorized, "two_factor_expired", "Sign in again.");
        var options = await handler.MakeRequestOptionsAsync(user, http);
        ceremony.Start(http, PasskeyCeremony.SecondStep, user.Id, options.AssertionState);
        return TypedResults.Ok(JsonDocument.Parse(options.RequestOptionsJson).RootElement.Clone());
    }

    /// <summary>After the password: the user's own passkey instead of the authenticator code (TOTP stays available).</summary>
    private static async Task<IResult> SecondStepAsync(AnswerRequest req, HttpContext http, SignInManager<AppUser> signIn, IPasskeyHandler<AppUser> handler,
        PasskeyCeremony ceremony, AuditLog audit)
    {
        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null) return Problem(StatusCodes.Status401Unauthorized, "two_factor_expired", "Sign in again.");
        if (!await signIn.CanSignInAsync(user) || await signIn.UserManager.IsLockedOutAsync(user))
        {
            await audit.RecordNowAsync(AuditActions.LoginLockedOut, "user", user.Id.ToString(), new { stage = "second_factor" }, user.Id, user.OrgId);
            return Problem(StatusCodes.Status401Unauthorized, "passkey_failed", Failed);
        }
        var state = ceremony.Take(http, PasskeyCeremony.SecondStep, user.Id);
        var result = state is null ? null : await handler.PerformAssertionAsync(new PasskeyAssertionContext
        {
            HttpContext = http, CredentialJson = req.Credential.GetRawText(), AssertionState = state,
        });
        if (state is null) // no or an expired challenge (another tab, too slow): not a guess, so no lockout count
        {
            await audit.RecordNowAsync(AuditActions.TwoFactorFailed, "user", user.Id.ToString(), new { method = "passkey", reason = "expired" }, user.Id, user.OrgId);
            return Problem(StatusCodes.Status401Unauthorized, "passkey_failed", Failed);
        }
        if (result is not { Succeeded: true, User: { } asserted } || asserted.Id != user.Id)
        {
            // As for a wrong authenticator code: counts toward lockout, and the lockout itself is audited.
            await signIn.UserManager.AccessFailedAsync(user);
            var lockedNow = await signIn.UserManager.IsLockedOutAsync(user);
            await audit.RecordNowAsync(lockedNow ? AuditActions.LoginLockedOut : AuditActions.TwoFactorFailed, "user", user.Id.ToString(),
                new { method = "passkey" }, user.Id, user.OrgId);
            return Problem(StatusCodes.Status401Unauthorized, "passkey_failed", Failed);
        }
        await signIn.UserManager.AddOrUpdatePasskeyAsync(user, result.Passkey);
        await signIn.UserManager.ResetAccessFailedCountAsync(user);
        await http.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
        await signIn.SignInAsync(user, isPersistent: false, authenticationMethod: "passkey");
        await audit.RecordNowAsync(AuditActions.TwoFactorSucceeded, "user", user.Id.ToString(), new { method = "passkey" }, user.Id, user.OrgId);
        return TypedResults.Ok(new AuthEndpoints.LoginResponse(AuthEndpoints.LoginStatus.SignedIn));
    }

    // ---- validation ------------------------------------------------------------------------------

    private static IRuleBuilderOptions<T, string> PasskeyName<T>(IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().MaximumLength(MaxNameLength).Must(PlainName).WithMessage("Use a short name of letters, numbers, spaces and punctuation.");

    /// <summary>No control, format (bidi overrides, zero-width) or other invisible characters: the name appears in emails (review L3).</summary>
    public static bool PlainName(string name) => !string.IsNullOrWhiteSpace(name) && name.All(c =>
        char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
            or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned));

    public sealed class RegisterValidator : AbstractValidator<RegisterRequest>
    {
        public RegisterValidator()
        {
            PasskeyName(RuleFor(x => x.Name));
            RuleFor(x => x.Credential).Must(c => c.ValueKind == JsonValueKind.Object).WithMessage("Send the passkey's answer.");
        }
    }

    public sealed class RenameValidator : AbstractValidator<RenameRequest>
    {
        public RenameValidator() => PasskeyName(RuleFor(x => x.Name));
    }

    public sealed class AnswerValidator : AbstractValidator<AnswerRequest>
    {
        public AnswerValidator() => RuleFor(x => x.Credential).Must(c => c.ValueKind == JsonValueKind.Object).WithMessage("Send the passkey's answer.");
    }
}
