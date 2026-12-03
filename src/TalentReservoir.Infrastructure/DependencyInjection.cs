using System.Security.Cryptography.X509Certificates;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Health;
using TalentReservoir.Infrastructure.Ids;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Storage;
using TalentReservoir.Infrastructure.Tenancy;
using TalentReservoir.Infrastructure.Time;

namespace TalentReservoir.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddTalentReservoirInfrastructure(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var settings = TalentReservoirSettings.From(configuration);
        services.AddSingleton(settings);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IIdGenerator, UuidV7Generator>();
        services.AddScoped<ITenantContext, TenantContext>();

        services.AddDbContext<AppDbContext>(o => DatabaseSetup.Configure(o, settings.DbApp));

        services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(
            new BasicAWSCredentials(settings.S3AccessKey ?? "missing", settings.S3SecretKey ?? "missing"),
            new AmazonS3Config
            {
                ServiceURL = settings.S3Endpoint.ToString(),
                AuthenticationRegion = settings.S3Region,
                ForcePathStyle = true,
                Timeout = TimeSpan.FromSeconds(10),
                MaxErrorRetry = 1,
            }));

        services.AddHttpClient(nameof(MeilisearchHealthCheck), c => c.Timeout = TimeSpan.FromSeconds(5));
        services.AddHttpClient(nameof(SandboxProbes), c => c.Timeout = TimeSpan.FromSeconds(5));
        services.AddHttpClient<GarageBootstrapper>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<SandboxProbes>();

        AddDataProtection(services, settings, environment);
        return services;
    }

    private static void AddDataProtection(IServiceCollection services, TalentReservoirSettings settings, IHostEnvironment environment)
    {
        var dp = services.AddDataProtection().SetApplicationName(ProductInfo.Slug);
        if (settings.DataProtectionKeysPath is { } path)
            dp.PersistKeysToFileSystem(new DirectoryInfo(path));

        if (settings.DataProtectionCertPath is { } certPath && File.Exists(certPath))
        {
            var cert = X509CertificateLoader.LoadPkcs12FromFile(certPath, settings.DataProtectionCertPassword);
            dp.ProtectKeysWithCertificate(cert);
        }
        else if (environment.IsProduction())
        {
            throw new InvalidOperationException(
                "Production requires TALENT_RESERVOIR_DP_KEYS_PATH and a Data Protection certificate (TALENT_RESERVOIR_DP_CERT_PATH).");
        }
    }

    /// <summary>Owner-role context for migrations only (CLAUDE.md: migrations run as talent_reservoir_owner).</summary>
    public static AppDbContext CreateOwnerContext(TalentReservoirSettings settings)
    {
        var cs = settings.DbOwner ?? throw new InvalidOperationException("TALENT_RESERVOIR_DB_OWNER is required to migrate.");
        var options = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseSetup.Configure(options, cs);
        return new AppDbContext(options.Options, new TenantContext(), new SystemClock(TimeProvider.System));
    }
}
