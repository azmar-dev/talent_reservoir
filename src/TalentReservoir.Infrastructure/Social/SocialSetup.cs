using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Social;

public static class SocialSetup
{
    /// <summary>API: settings and the connect links; encrypts only (ADR 0003).</summary>
    public static IServiceCollection AddSocialSettings(this IServiceCollection services)
    {
        services.TryAddScoped<AuditLog>();
        services.TryAddSingleton<SocialSecrets>();
        return services;
    }

    /// <summary>Worker: the Facebook and LinkedIn clients, the card renderer and the stages (doc 07).</summary>
    public static IServiceCollection AddSocialPublishing(this IServiceCollection services)
    {
        services.TryAddScoped<AuditLog>();
        services.TryAddScoped<EmailOutbox>();
        services.TryAddSingleton<SocialSecrets>();
        // No redirects: a 3xx would carry the Authorization header or the body somewhere unchecked.
        services.AddHttpClient<FacebookClient>(c => c.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHttpClient<LinkedInClient>(c => c.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHttpClient<JobCardRenderer>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
            c.MaxResponseContentBufferSize = JobCardRenderer.MaxOutputBytes;
        });
        services.AddScoped<SocialAccounts>();
        services.AddScoped<SocialDue>();
        services.AddScoped<SocialSweep>();
        services.AddScoped<SocialCheckStage>();
        services.AddScoped<IPipelineStage, SocialConnectStage>();
        services.AddScoped<IPipelineStage>(sp => sp.GetRequiredService<SocialCheckStage>());
        services.AddScoped<IPipelineStage, PostWriteStage>();
        services.AddScoped<IPipelineStage, PostRenderStage>();
        services.AddScoped<IPipelineStage, CardPreviewStage>();
        services.AddScoped<IPipelineStage, PostPublishStage>();
        return services;
    }
}
