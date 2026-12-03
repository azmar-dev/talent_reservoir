using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace TalentReservoir.Api.Security;

/// <summary>
/// 401/403 as problem details. Tells the SPA *why* a 403 happened when the user can fix it themselves:
/// "mfa_enrolment_required" (finish authenticator setup) or "step_up_required" (re-authenticate).
/// </summary>
public sealed class AuthResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Challenged)
        {
            await WriteAsync(context, StatusCodes.Status401Unauthorized, "unauthenticated", "Sign in first.");
            return;
        }
        if (authorizeResult.Forbidden)
        {
            var failed = authorizeResult.AuthorizationFailure?.FailedRequirements.ToList() ?? [];
            var (code, detail) =
                failed.OfType<MfaEnrolledRequirement>().Any() ? ("mfa_enrolment_required", "Set up two-factor sign-in first.")
                : failed.OfType<StepUpRequirement>().Any() ? ("step_up_required", "Confirm your password and authenticator code to continue.")
                : ("forbidden", "You do not have permission for this.");
            await WriteAsync(context, StatusCodes.Status403Forbidden, code, detail);
            return;
        }
        await _default.HandleAsync(next, context, policy, authorizeResult);
    }

    private static Task WriteAsync(HttpContext context, int status, string code, string detail) =>
        Results.Problem(statusCode: status, title: code, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code })
            .ExecuteAsync(context);
}
