using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Messaging;

public static class MessagingSetup
{
    /// <summary>Worker only (the API has no egress, ADR 0003). TALENT_RESERVOIR_EMAIL_TRANSPORT = graph | smtp | none.</summary>
    public static IServiceCollection AddEmailSending(this IServiceCollection services, TalentReservoirSettings settings, IHostEnvironment env)
    {
        switch (settings.EmailTransport)
        {
            case "graph":
                var graph = settings.GraphMail ?? throw new InvalidOperationException("EMAIL_TRANSPORT=graph needs the GRAPH_MAIL_* settings.");
                services.AddHttpClient(nameof(GraphEmailSender), c => c.Timeout = TimeSpan.FromSeconds(30));
                services.AddSingleton<IEmailSender>(sp => new GraphEmailSender(graph,
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(GraphEmailSender)), sp.GetRequiredService<TimeProvider>()));
                break;
            case "smtp":
                var smtp = settings.Smtp ?? throw new InvalidOperationException("EMAIL_TRANSPORT=smtp needs the SMTP_* settings.");
                if (smtp.Security.Equals("None", StringComparison.OrdinalIgnoreCase) && !env.IsDevelopment() && !env.IsEnvironment("Testing"))
                    throw new InvalidOperationException("SMTP without TLS is allowed in Development only.");
                services.AddSingleton<IEmailSender>(new SmtpEmailSender(smtp));
                break;
            case "none":
                services.AddSingleton<IEmailSender, DisabledEmailSender>();
                break;
            default:
                throw new InvalidOperationException("TALENT_RESERVOIR_EMAIL_TRANSPORT must be graph, smtp or none.");
        }
        services.AddScoped<OutboxEmailDispatcher>();
        return services;
    }
}
