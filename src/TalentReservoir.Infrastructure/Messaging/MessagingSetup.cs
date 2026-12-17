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
                throw new InvalidOperationException(
                    "TALENT_RESERVOIR_EMAIL_TRANSPORT=graph is no longer read from .env: set Microsoft 365 on Admin → System email (ADR 0029), and set the transport to none.");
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
