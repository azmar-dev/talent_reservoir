using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// Every sign-in (password, 2FA, refresh after enrolment) goes through <see cref="SignInWithClaimsAsync"/>:
/// it binds the cookie to a server-side session (claim "sid"), reusing the caller's session on a refresh.
/// Inactive accounts cannot sign in.
/// </summary>
public sealed class AppSignInManager(
    UserManager<AppUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<AppUser> claimsFactory,
    IOptions<IdentityOptions> optionsAccessor,
    ILogger<SignInManager<AppUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<AppUser> confirmation,
    SessionService sessions,
    AppDbContext db,
    IClock clock)
    : SignInManager<AppUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
{
    public override async Task<bool> CanSignInAsync(AppUser user) => user.IsActive && await base.CanSignInAsync(user);

    public override async Task SignInWithClaimsAsync(AppUser user, AuthenticationProperties? authenticationProperties, IEnumerable<Claim> additionalClaims)
    {
        var claims = additionalClaims.Where(c => c.Type != AppClaims.SessionId).ToList();
        var sessionId = await ReuseOrCreateSessionAsync(user);
        claims.Add(new Claim(AppClaims.SessionId, sessionId.ToString()));
        await base.SignInWithClaimsAsync(user, authenticationProperties ?? new AuthenticationProperties(), claims);
    }

    private async Task<Guid> ReuseOrCreateSessionAsync(AppUser user)
    {
        var current = Context.User;
        if (current.Identity?.IsAuthenticated == true
            && Guid.TryParse(current.FindFirstValue(AppClaims.SessionId), out var existing)
            && current.FindFirstValue(ClaimTypes.NameIdentifier) == user.Id.ToString()
            && await sessions.ValidateAsync(existing, user.Id) is not null)
        {
            return existing;
        }

        var session = await sessions.CreateAsync(
            user, Context.Connection.RemoteIpAddress?.ToString(), Context.Request.Headers.UserAgent.ToString());
        user.LastLoginAt = clock.UtcNow;
        await UserManager.UpdateAsync(user);
        await db.SaveChangesAsync();
        return session.Id;
    }
}
