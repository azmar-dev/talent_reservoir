using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Api.Security;

public static class AuthSetup
{
    /// <summary>Rate-limiter policy for sign-in, 2FA, reset and link endpoints: 10 per minute per IP (doc 06 §2).</summary>
    public const string AuthRateLimit = "auth";
    /// <summary>Rate-limiter policy for the readiness endpoint (review L4).</summary>
    public const string HealthRateLimit = "health";
    public const string SearchTextRateLimit = "search-text";

    public static IServiceCollection AddTalentReservoirAuth(this IServiceCollection services, IHostEnvironment env, TalentReservoirSettings settings)
    {
        // Development (plain http on a laptop) cannot use the __Host- prefix, which requires Secure.
        var dev = env.IsDevelopment();
        var secure = dev ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        var prefix = dev ? "" : "__Host-";

        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentRequest, HttpCurrentRequest>();
        services.AddTalentReservoirIdentity();
        services.Configure<IdentityPasskeyOptions>(o => PasskeyCeremony.Configure(o, settings)); // ADR 0021
        services.AddSingleton<PasskeyCeremony>();

        services.ConfigureApplicationCookie(o =>
        {
            o.Cookie.Name = prefix + "talent-reservoir";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = secure;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
            o.ExpireTimeSpan = Domain.Security.UserSession.SlidingLifetime; // 12 h absolute: enforced on the session row
            o.SlidingExpiration = true;
            o.Events.OnValidatePrincipal = SessionBinding.ValidateAsync;
            // An API never redirects to a login page.
            o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        });
        // Short-lived cookie between the password step and the TOTP step.
        services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme, o =>
        {
            o.Cookie.Name = prefix + "talent-reservoir-2fa";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = secure;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
            o.ExpireTimeSpan = TimeSpan.FromMinutes(5);
        });
        services.Configure<SecurityStampValidatorOptions>(o =>
        {
            o.ValidationInterval = TimeSpan.FromMinutes(1);
            o.OnRefreshingPrincipal = SessionBinding.KeepSessionOnRefresh;
        });

        services.AddAuthorization(Policies.Configure);
        services.AddSingleton<IAuthorizationHandler, MfaEnrolledHandler>();
        services.AddSingleton<IAuthorizationHandler, StepUpHandler>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, AuthResultHandler>();

        services.AddAntiforgery(o =>
        {
            o.HeaderName = RequestHardening.AntiforgeryHeader;
            o.Cookie.Name = prefix + "talent-reservoir-af";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = secure;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
        });

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(AuthRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // Deep text search is the one expensive search (doc 05 §5): per signed-in user (review M3).
            o.AddPolicy(SearchTextRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(HealthRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });

        // X-Forwarded-For/Proto are trusted only from the reverse proxy (doc 06 §9).
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
            foreach (var proxy in settings.KnownProxies) o.KnownProxies.Add(proxy);
            o.ForwardLimit = 1;
        });

        // Host header allow-list: the public host plus loopback for the container health probe.
        services.Configure<Microsoft.AspNetCore.HostFiltering.HostFilteringOptions>(o =>
        {
            o.AllowedHosts = [settings.PublicUrl.Host, "localhost", "127.0.0.1"];
            o.AllowEmptyHosts = false;
        });

        services.AddHsts(o => { o.MaxAge = TimeSpan.FromDays(365); o.IncludeSubDomains = false; });
        return services;
    }
}
