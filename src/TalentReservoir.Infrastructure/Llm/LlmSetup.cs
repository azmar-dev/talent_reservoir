using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Llm;

public static class LlmSetup
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    /// <summary>Worker: provider clients (the API has no egress and never calls a provider, ADR 0003).</summary>
    public static IServiceCollection AddLlm(this IServiceCollection services)
    {
        services.TryAddSingleton<LlmRateLimiter>();
        services.TryAddSingleton<LlmSecrets>();
        // No redirects: the key header and the CV text must never follow a 3xx to another host (review M2). Every
        // connection goes through the endpoint guard: public addresses only, unless the server owner lists the host
        // (ADR 0030). No proxy, so the guard sees the real destination.
        // HTTP/1.1 or 2 only: HTTP/3 (QUIC) opens its own socket and would bypass the ConnectCallback guard.
        services.AddHttpClient(LlmProviderRouter.HttpClientName, c =>
            {
                c.Timeout = Timeout;
                c.DefaultRequestVersion = System.Net.HttpVersion.Version11;
                c.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            })
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var listed = sp.GetRequiredService<TalentReservoirSettings>().LlmPrivateHosts;
                return new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = false,
                    ConnectCallback = (context, ct) => LlmEndpointGuard.ConnectAsync(listed, context.DnsEndPoint, ct),
                };
            });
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
