using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Jobs;

public static class JobSetup
{
    /// <summary>Job use cases for the API (needs Identity's UserDirectory, registered by AddAppIdentity).</summary>
    public static IServiceCollection AddJobs(this IServiceCollection services)
    {
        services.TryAddScoped<AuditLog>();
        services.AddScoped<JobCodeAllocator>();
        services.AddScoped<JobService>();
        services.AddScoped<Organizations.CompanyDirectory>();
        services.TryAddScoped<Pipeline.PipelineScheduler>();
        services.TryAddScoped<JobCodeResolver>();
        services.TryAddScoped<Social.JobPostService>();
        return services;
    }
}
