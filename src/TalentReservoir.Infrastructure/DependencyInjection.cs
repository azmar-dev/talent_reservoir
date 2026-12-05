using TalentReservoir.Infrastructure.Search;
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
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment, bool useDataProtection = true)
    {
        var settings = TalentReservoirSettings.From(configuration, allowPlainSecrets: environment.IsDevelopment());
        services.AddSingleton(settings);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IIdGenerator, UuidV7Generator>();
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped<ICurrentRequest, Security.SystemCurrentRequest>(); // the API registers the HTTP one after this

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
        services.AddSearch();
        services.AddSingleton<IObjectStore, S3ObjectStore>();
        services.AddScoped<Files.FileStorage>(); // transparent hot/archive reads, archive and purge (doc 03 §8)
        services.AddScoped<Media.MediaOrphanSweep>(); // branding objects nothing shows any more (nightly)
        services.AddScoped<Files.FileLifecycleDue>();
        services.AddScoped<Files.FileLifecycleSweep>();

        if (useDataProtection)
            AddDataProtection(services, settings, environment);
        return services;
    }

    private static void AddDataProtection(IServiceCollection services, TalentReservoirSettings settings, IHostEnvironment environment)
    {
        // API and Worker must share one persisted, certificate-encrypted key ring: the Worker decrypts
        // credentials the API encrypted. Only Development may run without it (ephemeral, in-memory keys).
        var strict = !environment.IsDevelopment();
        var path = settings.DataProtectionKeysPath;
        var certPath = settings.DataProtectionCertPath;
        if (strict && (path is null || certPath is null))
            throw new InvalidOperationException(
                "Outside Development, TALENT_RESERVOIR_DP_KEYS_PATH and TALENT_RESERVOIR_DP_CERT_PATH are both required.");
        if (certPath is not null && !File.Exists(certPath))
            throw new InvalidOperationException("The configured Data Protection certificate file does not exist.");

        var dp = services.AddDataProtection().SetApplicationName(ProductInfo.Slug);
        if (path is not null)
            dp.PersistKeysToFileSystem(new DirectoryInfo(path));
        if (certPath is not null)
        {
            // Rotation: add the new cert here and keep the old one via UnprotectKeysWithAnyCertificate (runbook).
            var cert = X509CertificateLoader.LoadPkcs12FromFile(certPath, settings.DataProtectionCertPassword);
            dp.ProtectKeysWithCertificate(cert);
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
