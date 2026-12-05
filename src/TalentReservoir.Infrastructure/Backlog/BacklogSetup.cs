using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TalentReservoir.Infrastructure.Backlog;

public static class BacklogSetup
{
    /// <summary>Admin → Backlog for the API (needs AddCandidates for the workspace).</summary>
    public static IServiceCollection AddBacklog(this IServiceCollection services)
    {
        services.TryAddScoped<BacklogService>();
        services.TryAddScoped<LegacyAliasMatcher>();
        return services;
    }
}
