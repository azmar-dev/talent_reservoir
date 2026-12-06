using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Media;
using TalentReservoir.Infrastructure.Persistence;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Organization look and feel (ADR 0007). GET /api/branding and the images are public so the sign-in page
/// can be branded; they hold nothing secret (the app is reachable only from the LAN/VPN).
/// </summary>
public static class BrandingEndpoints
{
    public static readonly IReadOnlyDictionary<string, MediaPurpose> Slots = new Dictionary<string, MediaPurpose>(StringComparer.Ordinal)
    {
        ["logo-light"] = MediaPurpose.LogoLight,
        ["logo-dark"] = MediaPurpose.LogoDark,
        ["icon"] = MediaPurpose.Icon,
    };

    public static IEndpointRouteBuilder MapBrandingEndpoints(this IEndpointRouteBuilder app)
    {
        var pub = app.MapGroup("/api/branding").WithTags("Branding").AllowAnonymous().RequireRateLimiting(AuthSetup.HealthRateLimit);
        pub.MapGet("", GetBrandingAsync).Produces<BrandingResponse>().WithName("GetBranding")
            .WithSummary("Colours, fonts and logos of the signed-in user's organization (or the only one, before sign-in).");
        pub.MapGet("/images/{id:guid}", GetImageAsync).Produces(StatusCodes.Status200OK, contentType: "image/png")
            .WithMetadata(new ImmutableImageAsset()).WithName("GetBrandingImage");

        var admin = app.MapGroup("/api/admin/organization/images").WithTags("Admin").RequireAuthorization(Policies.Admin);
        admin.MapGet("", ListImagesAsync).Produces<List<BrandingImageSlot>>().WithName("ListBrandingImages");
        admin.MapPost("/{slot}", UploadImageAsync)
            // No .Accepts(): its content-type routing would turn a wrong type into a 404 instead of 415.
            .Produces<BrandingImageInfo>(StatusCodes.Status202Accepted).WithName("UploadBrandingImage")
            .WithSummary("Body: the image bytes (PNG, JPEG or WebP, max 5 MB). Scanned and re-encoded before it is shown.");
        admin.MapDelete("/{slot}", RemoveImageAsync).WithName("RemoveBrandingImage");
        return app;
    }

    // ---- public --------------------------------------------------------------------------------

    private static async Task<IResult> GetBrandingAsync(AppDbContext db, ITenantContext tenant, BrandingImages images, TalentReservoirSettings settings, CancellationToken ct)
    {
        var orgId = await ResolveOrgAsync(db, tenant, settings, ct);
        if (orgId is null) return TypedResults.Ok(BrandingResponse.Neutral);

        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
        var b = OrgSettings.FromJson(org.SettingsJson).Branding;
        var active = await images.ActiveAsync(ct);
        string? Url(MediaPurpose p) => active.FirstOrDefault(a => a.Purpose == p) is { } a ? ImageUrl(a.Id) : null;
        return TypedResults.Ok(new BrandingResponse(
            string.IsNullOrWhiteSpace(b.DisplayName) ? org.Name : b.DisplayName,
            b.PrimaryColor, b.AccentColor, b.DarkSurfaceColor, b.MutedColor,
            b.HeadingFont, b.BodyFont, b.CornerStyle, b.HeaderStyle, b.DefaultMode,
            Url(MediaPurpose.LogoLight), Url(MediaPurpose.LogoDark), Url(MediaPurpose.Icon)));
    }

    private static async Task<IResult> GetImageAsync(Guid id, HttpContext http, AppDbContext db, ITenantContext tenant, BrandingImages images,
        TalentReservoirSettings settings, CancellationToken ct)
    {
        if (await ResolveOrgAsync(db, tenant, settings, ct) is null) return TypedResults.NotFound();
        var image = await images.OpenActiveAsync(id, ct);
        if (image is null) return TypedResults.NotFound();

        // Only clean PNGs made by the extractor are served. Caching, CSP and CORP come from ImmutableImageAsset.
        http.Response.Headers.ContentDisposition = "inline; filename=\"image.png\"";
        http.Response.RegisterForDisposeAsync(image);
        return TypedResults.Stream(image.Content, "image/png");
    }

    /// <summary>
    /// The signed-in user's org; before sign-in, the one named by TALENT_RESERVOIR_PUBLIC_ORG, else the only org
    /// if there is exactly one. Otherwise nothing (neutral theme). Sets the tenant (ADR 0002, 0007).
    /// </summary>
    private static async Task<Guid?> ResolveOrgAsync(AppDbContext db, ITenantContext tenant, TalentReservoirSettings settings, CancellationToken ct)
    {
        if (tenant.IsSet) return tenant.OrgId;
        var orgs = db.Organizations.AsNoTracking();
        if (settings.PublicOrgSlug is { } slug) orgs = orgs.Where(o => o.Slug == slug);
        var ids = await orgs.Select(o => o.Id).Take(2).ToListAsync(ct);
        if (ids.Count != 1) return null;
        tenant.SetTenant(ids[0]);
        return ids[0];
    }

    private static string ImageUrl(Guid id) => $"/api/branding/images/{id}";

    // ---- admin ---------------------------------------------------------------------------------

    private static async Task<IResult> ListImagesAsync(BrandingImages images, CancellationToken ct)
    {
        var states = await images.StatesAsync(ct);
        return TypedResults.Ok(states.Select(s => new BrandingImageSlot(
            Slots.Single(kv => kv.Value == s.Purpose).Key, Info(s.Active), Info(s.Latest))).ToList());
    }

    private static async Task<IResult> UploadImageAsync(string slot, HttpContext http, BrandingImages images, CancellationToken ct)
    {
        if (!Slots.TryGetValue(slot, out var purpose)) return TypedResults.NotFound();
        return await UploadAsync(http, (body, type) => images.UploadAsync(purpose, body, type, ct));
    }

    /// <summary>Checks the upload's type and size, then stores it with <paramref name="upload"/> (group or company slot).</summary>
    internal static async Task<IResult> UploadAsync(HttpContext http, Func<Stream, string, Task<MediaAsset>> upload)
    {
        var contentType = http.Request.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (contentType is null || !MediaAsset.AllowedContentTypes.ContainsKey(contentType))
            return Problem(StatusCodes.Status415UnsupportedMediaType, "unsupported_image", "Upload a PNG, JPEG or WebP image.");
        if (http.Request.ContentLength > MediaAsset.MaxUploadBytes)
            return Problem(StatusCodes.Status413PayloadTooLarge, "too_large", "The image must be 5 MB or smaller.");
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MediaAsset.MaxUploadBytes + 1;

        try
        {
            var asset = await upload(http.Request.Body, contentType);
            return TypedResults.Accepted(ImageUrl(asset.Id), Info(asset));
        }
        catch (ArgumentException e)
        {
            return Invalid("file", e.Message);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Problem(StatusCodes.Status413PayloadTooLarge, "too_large", "The image must be 5 MB or smaller.");
        }
    }

    private static async Task<IResult> RemoveImageAsync(string slot, BrandingImages images, CancellationToken ct)
    {
        if (!Slots.TryGetValue(slot, out var purpose)) return TypedResults.NotFound();
        await images.RemoveAsync(purpose, ct);
        return TypedResults.NoContent();
    }

    internal static BrandingImageInfo? Info(MediaAsset? a) => a is null ? null : new BrandingImageInfo(
        a.Id, a.Status.ToString(), a.Status == MediaStatus.Ready && a.Active ? ImageUrl(a.Id) : null, a.Width, a.Height, a.Error, a.CreatedAt);

    // ---- contracts -----------------------------------------------------------------------------

    public sealed record BrandingResponse(
        string? DisplayName, string? PrimaryColor, string? AccentColor, string? DarkSurfaceColor, string? MutedColor,
        string HeadingFont, string BodyFont, string CornerStyle, string HeaderStyle, string DefaultMode,
        string? LogoLightUrl, string? LogoDarkUrl, string? IconUrl)
    {
        public static readonly BrandingResponse Neutral = new(null, null, null, null, null, "system", "system", "soft", "plain", "light", null, null, null);
    }

    public sealed record BrandingImageSlot(string Slot, BrandingImageInfo? Active, BrandingImageInfo? Latest);
    public sealed record BrandingImageInfo(Guid Id, string Status, string? Url, int? Width, int? Height, string? Error, DateTimeOffset CreatedAt);
}
