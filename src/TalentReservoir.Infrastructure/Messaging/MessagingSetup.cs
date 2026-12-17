using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Messaging;

public static class MessagingSetup
{
    /// <summary>API side of Admin → System email: encrypts the secret only, never sends (ADR 0003, ADR 0029).</summary>
    public static IServiceCollection AddSystemEmailAdmin(this IServiceCollection services)
    {
        services.TryAddSingleton<EmailSettingsSecrets>();
        return services;
    }

    /// <summary>
    /// Worker only (the API has no egress, ADR 0003). Each org's sender comes from Admin → System email (ADR 0029).
    /// The server default for orgs without their own settings is TALENT_RESERVOIR_EMAIL_TRANSPORT = smtp | none:
    /// SMTP without credentials (Mailpit in development, or a relay that trusts this host).
    /// </summary>
    public static IServiceCollection AddEmailSending(this IServiceCollection services, TalentReservoirSettings settings, IHostEnvironment env)
    {
        switch (settings.EmailTransport)
        {
            case "smtp":
                var smtp = settings.Smtp ?? throw new InvalidOperationException("EMAIL_TRANSPORT=smtp needs TALENT_RESERVOIR_SMTP_HOST and SMTP_FROM.");
                if (smtp.Security.Equals("None", StringComparison.OrdinalIgnoreCase) && !env.IsDevelopment() && !env.IsEnvironment("Testing"))
                    throw new InvalidOperationException("SMTP without TLS is allowed in Development only.");
                services.AddSingleton<IEmailSender>(new SmtpEmailSender(smtp));
                break;
            case "none":
                services.AddSingleton<IEmailSender, DisabledEmailSender>();
                break;
            case "graph":
                // Left over from before ADR 0029: Microsoft 365 is set on Admin → System email now. Not a reason to stop
                // the Worker (that would stop all email over one stale line); warn and use no server default.
                services.AddSingleton<IEmailSender, DisabledEmailSender>();
                services.AddHostedService<LegacyGraphTransportWarning>();
                break;
            default:
                throw new InvalidOperationException("TALENT_RESERVOIR_EMAIL_TRANSPORT must be smtp or none (credentials go on Admin → System email).");
        }
        services.AddHttpClient(nameof(GraphEmailSender), c => c.Timeout = TimeSpan.FromSeconds(30));
        services.TryAddSingleton<EmailSettingsSecrets>();
        services.TryAddSingleton<OrgEmailSenders>();
        services.TryAddSingleton<IEmailSenderResolver>(sp => sp.GetRequiredService<OrgEmailSenders>());
        services.AddScoped<OutboxEmailDispatcher>();
        services.AddScoped<EmailTestDue>();
        services.AddScoped<EmailSettingsTester>();
        return services;
    }
}

/// <summary>Logs once at start that TALENT_RESERVOIR_EMAIL_TRANSPORT=graph in .env is ignored (ADR 0029).</summary>
internal sealed partial class LegacyGraphTransportWarning(Microsoft.Extensions.Logging.ILogger<LegacyGraphTransportWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Warn(logger);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "TALENT_RESERVOIR_EMAIL_TRANSPORT=graph is ignored: set Microsoft 365 on Admin → System email, and set the transport to none in .env.")]
    private static partial void Warn(Microsoft.Extensions.Logging.ILogger logger);
}
