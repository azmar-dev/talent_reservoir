using TalentReservoir.Infrastructure.Social;
using TalentReservoir.Infrastructure.Backlog;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Media;
using TalentReservoir.Infrastructure.Messaging;
using System.Security.Claims;
using FluentValidation;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;
using TalentReservoir.Api.Endpoints;
using TalentReservoir.Api.Hosting;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Health;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Health;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Logging;

if (Cli.IsCommand(args))
    return await Cli.RunAsync(args);

var builder = WebApplication.CreateBuilder(args);
var settings = TalentReservoirSettings.From(builder.Configuration, allowPlainSecrets: builder.Environment.IsDevelopment());
if (!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing")
    && settings.ProductionNetworkProblems() is { Count: > 0 } networkProblems)
    throw new InvalidOperationException(string.Join(" ", networkProblems));
if (!builder.Environment.IsDevelopment() && settings.RecoveryCodePepper is not { Length: >= 32 })
    throw new InvalidOperationException("TALENT_RESERVOIR_RECOVERY_PEPPER_FILE must name a secret of at least 32 characters (deploy/scripts/gen-secrets.sh creates it).");

builder.Services.AddSerilog((_, c) => LoggingSetup.Configure(c, builder.Configuration, "api"));
builder.Services.AddTalentReservoirInfrastructure(builder.Configuration, builder.Environment);
builder.Services.AddTalentReservoirAuth(builder.Environment, settings);
builder.Services.AddValidatorsFromAssemblyContaining<Program>(ServiceLifetime.Singleton);
builder.Services.AddScoped<UserAdmin>();
builder.Services.AddBrandingImages();
builder.Services.AddJobs();
builder.Services.AddMailSourceAdmin();
builder.Services.AddSocialSettings();
builder.Services.AddSystemEmailAdmin();
builder.Services.AddCandidates();
builder.Services.AddBacklog();
builder.Services.AddMemoryCache();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddOpenApi();

const string Ready = "ready";
var health = builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>(DependencyNames.Postgres, tags: [Ready])
    .AddCheck<MeilisearchHealthCheck>(DependencyNames.Meilisearch, tags: [Ready])
    .AddCheck<ObjectStorageHealthCheck>(DependencyNames.ObjectStorage, tags: [Ready]);
foreach (var name in DependencyNames.WorkerReported)
    health.AddCheck<WorkerReportedHealthCheck>(name, tags: [Ready]);

var app = builder.Build();

// Order matters: client IP and scheme first (from the trusted proxy only), then the network allow-list,
// headers, static files (public), authentication, tenant, authorization, antiforgery, endpoints.
app.UseForwardedHeaders();
app.UseSerilogRequestLogging(o => o.GetLevel = (ctx, _, ex) =>
    ex is not null || ctx.Response.StatusCode >= 500 ? Serilog.Events.LogEventLevel.Error
    : ctx.Request.Path.StartsWithSegments("/health") ? Serilog.Events.LogEventLevel.Verbose
    : Serilog.Events.LogEventLevel.Information);
app.UseExceptionHandler();
app.UseAllowedNetworks(settings);
app.UseSecurityHeaders();
if (!app.Environment.IsDevelopment())
    app.UseHsts();

// The React build (web/dist) is copied to wwwroot in the image. Public: it holds no data.
app.UseDefaultFiles();
app.UseStaticFiles();

app.UseRouting();
app.UseBodySizeLimits();
app.UseRateLimiter();
app.UseAuthentication();
app.Use(async (ctx, next) =>
{
    // ADR 0002: the tenant of a request is the signed-in user's org.
    if (ctx.User.Identity?.IsAuthenticated == true && Guid.TryParse(ctx.User.FindFirstValue(AppClaims.OrgId), out var orgId))
        ctx.RequestServices.GetRequiredService<ITenantContext>().SetTenant(orgId);
    await next(ctx);
});
app.UseAuthorization();
app.UseApiAntiforgery();

app.MapGet("/health/live", () => TypedResults.Ok(new { status = "Healthy" }))
    .AllowAnonymous().ExcludeFromDescription();
app.MapGet("/health/ready", async (HttpContext ctx, HealthCheckService checks, IMemoryCache cache) =>
    {
        // Cached for 5 s so the endpoint cannot be used to hammer the dependencies (review L4).
        var report = await cache.GetOrCreateAsync("health:ready", e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(5);
            return checks.CheckHealthAsync(c => c.Tags.Contains(Ready), ctx.RequestAborted);
        });
        ctx.Response.StatusCode = report!.Status == HealthStatus.Unhealthy ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK;
        var isAdmin = ctx.User.IsInRole(Roles.Admin) && ctx.User.FindFirstValue(AppClaims.MfaEnrolled) == "1";
        await HealthResponseWriter.WriteAsync(ctx, report, details: isAdmin);
    })
    .AllowAnonymous().RequireRateLimiting(AuthSetup.HealthRateLimit).ExcludeFromDescription();

// The OpenAPI document is for development and for the test that regenerates web/src/api/openapi.json.
if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
    app.MapOpenApi().AllowAnonymous();

app.MapSystemEndpoints();
app.MapAuthEndpoints();
app.MapAccountEndpoints();
app.MapAdminEndpoints();
app.MapBrandingEndpoints();
app.MapCompanyEndpoints();
app.MapJobEndpoints();
app.MapMailSourceEndpoints();
app.MapPipelineEndpoints();
app.MapBlockedSenderEndpoints();
app.MapCandidateAdminEndpoints();
app.MapAiAdminEndpoints();
app.MapScoringEndpoints();
app.MapSearchEndpoints();
app.MapCandidateEndpoints();
app.MapExportEndpoints();
app.MapPasskeyEndpoints();
app.MapBacklogEndpoints();
app.MapSocialEndpoints();
app.MapJobPostEndpoints();
app.MapStorageEndpoints();
app.MapEmailSettingsEndpoints();

// Unknown /api routes are 404s, never the SPA.
app.MapFallback("/api/{**rest}", () => Results.NotFound()).AllowAnonymous();
app.MapFallbackToFile("index.html").AllowAnonymous();

await app.RunAsync();
return 0;

/// <summary>Entry point type, public for WebApplicationFactory in integration tests.</summary>
public partial class Program;
