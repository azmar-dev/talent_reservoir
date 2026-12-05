using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using TalentReservoir.Application.Mail;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Jobs;

namespace TalentReservoir.Infrastructure.Mail;

public static class MailSetup
{
    /// <summary>API side: storing encrypted source settings. The API never calls a mail provider (ADR 0003).</summary>
    public static IServiceCollection AddMailSourceAdmin(this IServiceCollection services)
    {
        services.TryAddSingleton<MailSourceSecrets>();
        return services;
    }

    /// <summary>Worker side: providers, sync and connection tests (doc 03 §1).</summary>
    public static IServiceCollection AddMailIngestion(this IServiceCollection services, TalentReservoirSettings settings)
    {
        // Tokens and mail travel over these: TLS only (plain http is allowed for a loopback test server).
        foreach (var url in new[] { settings.GraphApiUrl, settings.GraphLoginUrl })
            if (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback)
                throw new InvalidOperationException("TALENT_RESERVOIR_GRAPH_URL and TALENT_RESERVOIR_GRAPH_LOGIN_URL must use https.");
        return services.AddMailIngestion(new GraphApiSettings(settings.GraphApiUrl, settings.GraphLoginUrl), new MailSyncSettings(settings.MailPollInterval));
    }

    public static IServiceCollection AddMailIngestion(this IServiceCollection services, GraphApiSettings graph, MailSyncSettings sync)
    {
        services.AddMailSourceAdmin();
        services.TryAddSingleton(graph);
        services.TryAddSingleton(sync);
        services.TryAddSingleton<GraphTokenProvider>();
        services.AddHttpClient<GraphMailSource>(c =>
            {
                c.Timeout = TimeSpan.FromMinutes(5);
                c.MaxResponseContentBufferSize = GraphMailSource.MaxResponseBytes; // review M1
            })
            // Redirects would bypass the Graph host check and could re-post the credential elsewhere (review L1).
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false })
            .AddResilienceHandler("graph", AddGraphRetries);
        services.AddTransient<IMailSource>(sp => sp.GetRequiredService<GraphMailSource>());
        services.AddTransient<IMailSource, GmailMailSource>();
        services.AddTransient<IMailSource, ImapMailSource>();
        services.TryAddScoped<JobCodeResolver>();
        services.AddScoped<MailSourceClaimer>();
        services.AddScoped<MailSyncer>();
        services.TryAddScoped<Backlog.LegacyAliasMatcher>();
        services.AddScoped<MailSourceTester>();
        return services;
    }

    /// <summary>
    /// Throttling (doc 03 §1.1): retry 429, 503, 504 and network errors with exponential backoff, honouring
    /// Retry-After. Each attempt has its own timeout; a stream that is being read is not cut off.
    /// </summary>
    public static void AddGraphRetries(ResiliencePipelineBuilder<HttpResponseMessage> b)
    {
        b.AddRetry(new HttpRetryStrategyOptions
        {
            MaxRetryAttempts = 4,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            Delay = TimeSpan.FromSeconds(2),
            MaxDelay = TimeSpan.FromMinutes(2),
            ShouldRetryAfterHeader = true,
        });
        b.AddTimeout(TimeSpan.FromSeconds(100));
    }
}
