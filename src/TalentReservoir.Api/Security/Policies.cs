using Microsoft.AspNetCore.Authorization;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Api.Security;

/// <summary>
/// Authorization policies (doc 06 §6). Every endpoint declares one; an integration test enforces it.
/// The fallback policy (<see cref="SignedIn"/>) protects anything that forgets.
/// </summary>
public static class Policies
{
    /// <summary>Signed in with a completed authenticator enrolment. The default for every endpoint.</summary>
    public const string SignedIn = "SignedIn";
    /// <summary>Signed in, enrolment may still be pending: only /me, logout and the enrolment endpoints.</summary>
    public const string Enrolling = "Enrolling";
    public const string Admin = "Admin";
    public const string RecruiterOrAdmin = "RecruiterOrAdmin";
    /// <summary>Re-authenticated (password + TOTP) in this session within the last 10 minutes. Add on top of a role policy.</summary>
    public const string StepUp = "StepUp";

    public static void Configure(AuthorizationOptions o)
    {
        var signedIn = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().AddRequirements(new MfaEnrolledRequirement()).Build();
        o.AddPolicy(SignedIn, signedIn);
        o.DefaultPolicy = signedIn;
        o.FallbackPolicy = signedIn;
        o.AddPolicy(Enrolling, p => p.RequireAuthenticatedUser());
        o.AddPolicy(Admin, p => p.Combine(signedIn).RequireRole(Roles.Admin));
        o.AddPolicy(RecruiterOrAdmin, p => p.Combine(signedIn).RequireRole(Roles.Admin, Roles.Recruiter));
        o.AddPolicy(StepUp, p => p.Combine(signedIn).AddRequirements(new StepUpRequirement()));
    }
}

public sealed class MfaEnrolledRequirement : IAuthorizationRequirement;

public sealed class StepUpRequirement : IAuthorizationRequirement;

public sealed class MfaEnrolledHandler : AuthorizationHandler<MfaEnrolledRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, MfaEnrolledRequirement requirement)
    {
        if (context.User.FindFirst(AppClaims.MfaEnrolled)?.Value == "1")
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

public sealed class StepUpHandler(TalentReservoir.Application.Abstractions.IClock clock) : AuthorizationHandler<StepUpRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, StepUpRequirement requirement)
    {
        if (context.Resource is HttpContext http && SessionBinding.Current(http) is { } session && session.HasStepUpAt(clock.UtcNow))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
