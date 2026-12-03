using System.Globalization;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace TalentReservoir.Infrastructure.Logging;

/// <summary>Serilog JSON to stdout, optional Seq. Never log PII or secrets (CLAUDE.md rules 7, 9).</summary>
public static class LoggingSetup
{
    public static LoggerConfiguration Configure(LoggerConfiguration config, IConfiguration configuration, string service)
    {
        config
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
            // Failed checks are reported by /health/ready (and the Worker logs a warning); the framework would
            // otherwise log a full stack trace on every poll.
            .MinimumLevel.Override("Microsoft.Extensions.Diagnostics.HealthChecks", LogEventLevel.Fatal)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("service", service)
            .WriteTo.Console(new RenderedCompactJsonFormatter());
        if (configuration["TALENT_RESERVOIR_SEQ_URL"] is { Length: > 0 } seq)
            config.WriteTo.Seq(seq, formatProvider: CultureInfo.InvariantCulture);
        return config;
    }
}
