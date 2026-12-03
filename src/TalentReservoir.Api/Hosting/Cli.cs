using Microsoft.EntityFrameworkCore;
using TalentReservoir.Infrastructure;
using TalentReservoir.Infrastructure.Logging;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Storage;

namespace TalentReservoir.Api.Hosting;

/// <summary>
/// `talent-reservoir` commands run through the API image:
///   migrate      apply EF migrations as the owner role, then bootstrap object storage (idempotent)
///   healthcheck  container health probe: GET /health/live on localhost
/// </summary>
public static class Cli
{
    public static bool IsCommand(string[] args) => args.Length > 0 && args[0] is "migrate" or "healthcheck";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args[0] == "healthcheck")
            return await HealthcheckAsync();

        var builder = Host.CreateApplicationBuilder(args);
        Serilog.SerilogServiceCollectionExtensions.AddSerilog(builder.Services, (_, c) => LoggingSetup.Configure(c, builder.Configuration, "migrate"));
        builder.Services.AddTalentReservoirInfrastructure(builder.Configuration, builder.Environment, useDataProtection: false);
        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILogger<Program>>();
        var settings = host.Services.GetRequiredService<TalentReservoirSettings>();

        await using (var db = DependencyInjection.CreateOwnerContext(settings))
        {
            var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
            await db.Database.MigrateAsync();
            CliLog.Migrated(logger, pending.Count);
        }

        await host.Services.GetRequiredService<GarageBootstrapper>().RunAsync(CancellationToken.None);
        return 0;
    }

    private static async Task<int> HealthcheckAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var resp = await http.GetAsync(new Uri("http://127.0.0.1:8080/health/live"));
            return resp.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException)
        {
            return 1;
        }
        catch (TaskCanceledException)
        {
            return 1;
        }
    }
}

internal static partial class CliLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Database migrated ({Count} migration(s) applied).")]
    public static partial void Migrated(ILogger logger, int count);
}
