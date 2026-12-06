using System.Reflection;
using TalentReservoir.Domain;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Api.Endpoints;

public static class SystemEndpoints
{
    public static IEndpointRouteBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/system").WithTags("System");

        // Public on purpose: every page shows the product, its license and where its source is (AGPL-3.0 §13, ADR 0023).
        group.MapGet("/info", (IHostEnvironment env, TalentReservoirSettings settings) => TypedResults.Ok(new SystemInfo(
                ProductInfo.Name,
                typeof(SystemEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
                env.EnvironmentName,
                ProductInfo.License,
                settings.SourceUrl.ToString())))
            .AllowAnonymous()
            .WithName("GetSystemInfo")
            .WithSummary("Product name, version, environment, license and source address.");

        return app;
    }

    public sealed record SystemInfo(string Product, string Version, string Environment, string License, string SourceUrl);
}
