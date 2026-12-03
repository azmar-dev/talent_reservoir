using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Media;

public static class MediaSetup
{
    /// <summary>API: upload and serve branding images (bytes only, never opened).</summary>
    public static IServiceCollection AddBrandingImages(this IServiceCollection services)
    {
        services.TryAddScoped<AuditLog>();
        services.AddScoped<BrandingImages>();
        return services;
    }

    /// <summary>Worker: scan with ClamAV and re-encode in the extractor (needs the sandbox networks).</summary>
    public static IServiceCollection AddMediaProcessing(this IServiceCollection services)
    {
        services.TryAddScoped<AuditLog>();
        services.AddSingleton<IVirusScanner, ClamAvScanner>();
        services.AddHttpClient<IImageNormalizer, ExtractorImageNormalizer>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
            c.MaxResponseContentBufferSize = ExtractorImageNormalizer.MaxOutputBytes; // chunked answers are bounded too
        });
        services.AddScoped<MediaAssetProcessor>();
        services.AddScoped<MediaAssetHandler>();
        return services;
    }
}
