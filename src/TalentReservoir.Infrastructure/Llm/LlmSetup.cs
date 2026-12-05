using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Llm;

namespace TalentReservoir.Infrastructure.Llm;

public static class LlmSetup
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    /// <summary>Worker: provider clients (the API has no egress and never calls a provider, ADR 0003).</summary>
    public static IServiceCollection AddLlm(this IServiceCollection services)
    {
        services.TryAddSingleton<LlmRateLimiter>();
        services.TryAddSingleton<LlmSecrets>();
        // No redirects: the key header and the CV text must never follow a 3xx to another host (review M2).
        services.AddHttpClient(LlmProviderRouter.HttpClientName, c => c.Timeout = Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddScoped<LlmProviderRouter>();
        services.TryAddScoped<ILlmProviderRouter>(sp => sp.GetRequiredService<LlmProviderRouter>());
        services.TryAddScoped<LlmGateway>();
        services.TryAddScoped<ILlmProviderFactory>(sp => sp.GetRequiredService<LlmProviderRouter>());
        services.TryAddScoped<LlmBatching>();
        services.TryAddScoped<LlmBatchProcessor>();
        services.TryAddScoped<LlmBatchOrgs>();
        return services;
    }
}
