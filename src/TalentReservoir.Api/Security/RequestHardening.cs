using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Api.Security;

public static partial class RequestHardening
{
    public const string AntiforgeryHeader = "X-XSRF-TOKEN";

    /// <summary>
    /// Defense in depth on top of the firewall (doc 06 §9): only clients inside TALENT_RESERVOIR_ALLOWED_NETWORKS
    /// (office LAN + VPN) are served. Loopback is always allowed (container health probe).
    /// </summary>
    public static IApplicationBuilder UseAllowedNetworks(this IApplicationBuilder app, TalentReservoirSettings settings)
    {
        var networks = settings.AllowedNetworks;
        if (networks.Count == 0) return app;
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("AllowedNetworks");
        return app.Use(async (ctx, next) =>
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
            if (ip is not null && (IPAddress.IsLoopback(ip) || networks.Any(n => n.Contains(ip))))
            {
                await next(ctx);
                return;
            }
            Log.Blocked(logger, ip?.ToString() ?? "unknown");
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        });
    }

    /// <summary>Security headers on every response (doc 06 §9).</summary>
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        ctx.Response.OnStarting(() =>
        {
            var h = ctx.Response.Headers;
            // Always overwritten: endpoints cannot weaken these by accident. The one exception is opt-in
            // metadata for immutable public images, whose headers are stricter still (review M2, ADR 0007).
            var image = ctx.Response.StatusCode == StatusCodes.Status200OK
                && ctx.GetEndpoint()?.Metadata.GetMetadata<ImmutableImageAsset>() is not null;
            var file = ctx.GetEndpoint()?.Metadata.GetMetadata<SandboxedFile>() is not null;
            h.ContentSecurityPolicy = image || file
                ? "default-src 'none'; sandbox"
                : "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
                                      "object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'; worker-src 'self' blob:";
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            if (image)
            {
                h.CacheControl = "private, max-age=31536000, immutable"; // the URL changes with every upload
                h["Cross-Origin-Resource-Policy"] = "same-origin";
            }
            else if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                h.CacheControl = "no-store";
            }
            return Task.CompletedTask;
        });
        await next(ctx);
    });

    /// <summary>
    /// Enforces an endpoint's <see cref="BodySizeLimit"/> before the body is read: a declared Content-Length over
    /// the limit gets 413 at once, and the server's own limit is lowered for chunked bodies. Runs after routing.
    /// </summary>
    public static IApplicationBuilder UseBodySizeLimits(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (ctx.GetEndpoint()?.Metadata.GetMetadata<BodySizeLimit>() is { } limit)
        {
            if (ctx.Request.ContentLength > limit.MaxRequestBodySize)
            {
                await Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "too_large", detail: "The request is too large.",
                    extensions: new Dictionary<string, object?> { ["code"] = "too_large" }).ExecuteAsync(ctx);
                return;
            }
            if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
                feature.MaxRequestBodySize = limit.MaxRequestBodySize;
        }
        await next(ctx);
    });

    /// <summary>
    /// Every state-changing /api request must carry the antiforgery header token (doc 06 §4), anonymous ones
    /// included (prevents login CSRF). Runs after authentication because tokens are bound to the user.
    /// </summary>
    public static IApplicationBuilder UseApiAntiforgery(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(ctx.Request.Method)
            && !HttpMethods.IsHead(ctx.Request.Method) && !HttpMethods.IsOptions(ctx.Request.Method))
        {
            var antiforgery = ctx.RequestServices.GetRequiredService<IAntiforgery>();
            if (!await antiforgery.IsRequestValidAsync(ctx))
            {
                await Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "antiforgery",
                        detail: "Missing or invalid antiforgery token. Reload the page.",
                        extensions: new Dictionary<string, object?> { ["code"] = "antiforgery" })
                    .ExecuteAsync(ctx);
                return;
            }
        }
        await next(ctx);
    });

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Request from {Ip} rejected: outside the allowed networks.")]
        public static partial void Blocked(ILogger logger, string ip);
    }
}

/// <summary>
/// Endpoint metadata: the response is an immutable image (a URL that changes with its content). The security
/// headers middleware then sends a sandboxing CSP and long private caching instead of no-store.
/// </summary>
public sealed class ImmutableImageAsset;

/// <summary>A file served to the app (a sanitized CV PDF): never rendered by the browser itself (sandboxed, no-store).</summary>
public sealed class SandboxedFile;

/// <summary>Endpoint metadata: the most a request body may hold. Enforced by <c>UseBodySizeLimits</c>.</summary>
public sealed class BodySizeLimit(long bytes) : Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata
{
    public long? MaxRequestBodySize => bytes;
}
