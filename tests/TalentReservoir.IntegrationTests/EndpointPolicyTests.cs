using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Doc 06 §6: every endpoint declares a policy. Endpoints open to anonymous callers must be listed here
/// on purpose. (Done over the real endpoint table rather than with NetArchTest: minimal-API lambdas have
/// no attributes to scan. See ADR 0006.)
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class EndpointPolicyTests(PostgresFixture pg) : IDisposable
{
    private readonly TestApi _api = new(pg);

    private static readonly HashSet<string> AnonymousAllowed =
    [
        "GET /health/live", "GET /health/ready", "GET /api/system/info", "GET /api/antiforgery", "GET /api/branding/", "GET /api/branding/images/{id:guid}",
        "POST /api/auth/login", "POST /api/auth/login/2fa", "POST /api/auth/invites/inspect", "POST /api/auth/invites/accept",
        "POST /api/auth/password/forgot", "POST /api/auth/password/reset", "POST /api/auth/email/confirm", "POST /api/auth/lock",
        "GET /openapi/{documentName}.json",
        "* /api/{**rest}", "GET,HEAD {*path:nonfile}",
    ];

    [Fact]
    public void Every_endpoint_has_a_policy_or_is_deliberately_anonymous()
    {
        using var _ = _api.Client(); // starts the host
        var endpoints = _api.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.NotEmpty(endpoints);
        var problems = new List<string>();
        foreach (var e in endpoints)
        {
            var methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
            var key = $"{(methods is { Count: > 0 } ? string.Join(',', methods) : "*")} {e.RoutePattern.RawText}";
            var anonymous = e.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            var hasPolicy = e.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => !string.IsNullOrEmpty(a.Policy) || !string.IsNullOrEmpty(a.Roles))
                            || e.Metadata.GetOrderedMetadata<AuthorizationPolicy>().Any();
            if (anonymous && !AnonymousAllowed.Contains(key)) problems.Add($"{key} allows anonymous access but is not on the allow-list");
            if (!anonymous && !hasPolicy) problems.Add($"{key} declares no policy");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    public void Dispose() => _api.Dispose();
}
