using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Candidates;

public static class CandidateSetup
{
    public static IServiceCollection AddCandidates(this IServiceCollection services)
    {
        services.TryAddScoped<AuditLog>();
        services.TryAddScoped<CandidateLocks>();
        services.TryAddScoped<CandidateRecords>();
        services.TryAddScoped<CandidateResolver>();
        services.TryAddScoped<CandidateMergeService>();
        services.TryAddScoped<CandidateWorkspace>();
        services.TryAddScoped<CandidateEraser>();
        services.TryAddScoped<SkillCatalog>();
        services.TryAddScoped<ProfileBuilder>();
        services.TryAddScoped<Scoring.SkillKeys>();
        services.TryAddScoped<Scoring.ReservoirMatcher>();
        services.TryAddScoped<Pipeline.PipelineScheduler>();
        services.TryAddSingleton<Llm.LlmSecrets>();
        return services;
    }
}
