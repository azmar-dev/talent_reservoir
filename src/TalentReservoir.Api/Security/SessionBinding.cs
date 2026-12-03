using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Api.Security;

/// <summary>
/// Ties the auth cookie to a row in user_sessions (doc 06 §4). Checked on every request, so revoking a
/// session, deactivating a user or a password change takes effect immediately; then Identity's
/// security-stamp check runs as well.
/// </summary>
public static class SessionBinding
{
    private const string ItemKey = "talent-reservoir.session";

    public static UserSession? Current(HttpContext http) => http.Items[ItemKey] as UserSession;

    public static Guid? CurrentId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(AppClaims.SessionId), out var id) ? id : null;

    public static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        var principal = ctx.Principal;
        if (principal is null
            || CurrentId(principal) is not { } sessionId
            || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            await RejectAsync(ctx);
            return;
        }

        var sessions = ctx.HttpContext.RequestServices.GetRequiredService<SessionService>();
        var session = await sessions.ValidateAsync(sessionId, userId, ctx.HttpContext.RequestAborted);
        if (session is null)
        {
            await RejectAsync(ctx);
            return;
        }

        ctx.HttpContext.Items[ItemKey] = session;
        await SecurityStampValidator.ValidatePrincipalAsync(ctx);
    }

    /// <summary>Keeps the session id when the security-stamp validator re-issues the principal.</summary>
    public static Task KeepSessionOnRefresh(SecurityStampRefreshingPrincipalContext ctx)
    {
        if (ctx.CurrentPrincipal?.FindFirst(AppClaims.SessionId) is { } sid && ctx.NewPrincipal?.Identity is ClaimsIdentity identity)
        {
            if (identity.FindFirst(AppClaims.SessionId) is { } existing) identity.RemoveClaim(existing);
            identity.AddClaim(new Claim(AppClaims.SessionId, sid.Value));
        }
        return Task.CompletedTask;
    }

    private static async Task RejectAsync(CookieValidatePrincipalContext ctx)
    {
        ctx.RejectPrincipal();
        await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
    }
}
