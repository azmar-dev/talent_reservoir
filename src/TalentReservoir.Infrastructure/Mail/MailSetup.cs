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
        foreach (var url in new[] { settings.GraphApiUrl, settings.GraphLoginUrl, settings.Google.GmailBase, settings.Google.TokenUrl })
            if (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback)
                throw new InvalidOperationException("The Graph and Google mail endpoints (TALENT_RESERVOIR_GRAPH_*, _GMAIL_URL, _GOOGLE_TOKEN_URL) must use https.");
        return services.AddMailIngestion(new GraphApiSettings(settings.GraphApiUrl, settings.GraphLoginUrl), new MailSyncSettings(settings.MailPollInterval),
            settings.Google, settings.Imap);
    }

    public static IServiceCollection AddMailIngestion(this IServiceCollection services, GraphApiSettings graph, MailSyncSettings sync,
        GoogleApiSettings? google = null, ImapSettings? imap = null)
    {
        services.AddMailSourceAdmin();
        services.TryAddSingleton(imap ?? ImapSettings.Default);
        services.TryAddSingleton(graph);
        services.TryAddSingleton(google ?? GoogleApiSettings.Default);
        services.TryAddSingleton<GoogleTokenProvider>();
        services.AddHttpClient<GmailMailSource>(c =>
            {
                c.Timeout = TimeSpan.FromMinutes(5);
                c.MaxResponseContentBufferSize = GmailMailSource.MaxResponseBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false })
            // No retry of a POST: the token endpoint redeems a single-use code (review A-M2).
            .AddResilienceHandler("gmail", AddGoogleRetries);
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
        services.AddTransient<IMailSource>(sp => sp.GetRequiredService<GmailMailSource>());
        services.AddTransient<IMailSource, ImapMailSource>(); // disposed with the scope: one connection per pass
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
    public static void AddGoogleRetries(ResiliencePipelineBuilder<HttpResponseMessage> b)
    {
        var retry = Retries();
        retry.DisableForUnsafeHttpMethods();
        b.AddRetry(retry);
        b.AddTimeout(TimeSpan.FromSeconds(100));
    }

    public static void AddGraphRetries(ResiliencePipelineBuilder<HttpResponseMessage> b)
    {
        b.AddRetry(Retries());
        b.AddTimeout(TimeSpan.FromSeconds(100));
    }

    private static HttpRetryStrategyOptions Retries() => new()
    {
        MaxRetryAttempts = 4,
        BackoffType = DelayBackoffType.Exponential,
        UseJitter = true,
        Delay = TimeSpan.FromSeconds(2),
        MaxDelay = TimeSpan.FromMinutes(2),
        ShouldRetryAfterHeader = true,
    };
}
