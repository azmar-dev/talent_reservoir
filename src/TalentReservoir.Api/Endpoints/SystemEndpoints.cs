using System.Reflection;
using TalentReservoir.Domain;

namespace TalentReservoir.Api.Endpoints;

public static class SystemEndpoints
{
    public static IEndpointRouteBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/system").WithTags("System");

        // Phase 0 has no authentication yet. Phase 1 adds policies to every endpoint (architecture test).
        group.MapGet("/info", (IHostEnvironment env) => TypedResults.Ok(new SystemInfo(
                ProductInfo.Name,
                typeof(SystemEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
                env.EnvironmentName)))
            .AllowAnonymous()
            .WithName("GetSystemInfo")
            .WithSummary("Product name, version and environment.");

        return app;
    }

    public sealed record SystemInfo(string Product, string Version, string Environment);
}
