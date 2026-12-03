using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;
using TalentReservoir.Api.Endpoints;
using TalentReservoir.Api.Hosting;
using TalentReservoir.Application.Health;
using TalentReservoir.Infrastructure;
using TalentReservoir.Infrastructure.Logging;
using TalentReservoir.Infrastructure.Health;

if (Cli.IsCommand(args))
    return await Cli.RunAsync(args);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSerilog((_, c) => LoggingSetup.Configure(c, builder.Configuration, "api"));
builder.Services.AddTalentReservoirInfrastructure(builder.Configuration, builder.Environment);
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

const string Ready = "ready";
var health = builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>(DependencyNames.Postgres, tags: [Ready])
    .AddCheck<MeilisearchHealthCheck>(DependencyNames.Meilisearch, tags: [Ready])
    .AddCheck<ObjectStorageHealthCheck>(DependencyNames.ObjectStorage, tags: [Ready]);
foreach (var name in DependencyNames.WorkerReported)
    health.AddCheck<WorkerReportedHealthCheck>(name, tags: [Ready]);

var app = builder.Build();

app.UseSerilogRequestLogging(o => o.GetLevel = (ctx, _, ex) =>
    ex is not null || ctx.Response.StatusCode >= 500 ? Serilog.Events.LogEventLevel.Error
    : ctx.Request.Path.StartsWithSegments("/health") ? Serilog.Events.LogEventLevel.Verbose
    : Serilog.Events.LogEventLevel.Information);
app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = c => c.Tags.Contains(Ready),
    ResponseWriter = HealthResponseWriter.WriteAsync,
    ResultStatusCodes =
    {
        [HealthStatus.Healthy] = StatusCodes.Status200OK,
        [HealthStatus.Degraded] = StatusCodes.Status200OK,
        [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
    },
}).AllowAnonymous();

if (app.Environment.IsDevelopment())
    app.MapOpenApi().AllowAnonymous();

app.MapSystemEndpoints();

// Unknown /api routes are 404s, never the SPA.
app.MapFallback("/api/{**rest}", () => Results.NotFound()).AllowAnonymous();

// The React build (web/dist) is copied to wwwroot in the image.
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapFallbackToFile("index.html").AllowAnonymous();

await app.RunAsync();
return 0;

/// <summary>Entry point type, public for WebApplicationFactory in integration tests.</summary>
public partial class Program;
