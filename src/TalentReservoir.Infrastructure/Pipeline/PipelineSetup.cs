using TalentReservoir.Application.Llm;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Llm;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Media;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Pipeline;

public static class PipelineSetup
{
    /// <summary>
    /// Worker only: the threat pipeline stages (mailbox → quarantine → ClamAV → extractor → cv-clean). Needs the
    /// sandbox networks and the mail ingestion services (AddMailIngestion).
    /// </summary>
    public static IServiceCollection AddThreatPipeline(this IServiceCollection services, PipelineSettings settings)
    {
        services.AddSingleton(settings);
        services.TryAddScoped<AuditLog>();
        services.TryAddSingleton<IVirusScanner, ClamAvScanner>();
        services.AddHttpClient<IDocumentExtractor, ExtractorDocumentClient>(c =>
        {
            c.Timeout = ExtractorDocumentClient.Timeout;
            c.MaxResponseContentBufferSize = ExtractorDocumentClient.MaxResponseBytes;
        });
        services.AddScoped<PipelineScheduler>();
        services.AddScoped<AttachmentTransitions>();
        services.AddScoped<IPipelineStage, MessageAttachmentsStage>();
        services.AddScoped<IPipelineStage, AttachmentFetchStage>();
        services.AddScoped<IPipelineStage, AttachmentScanStage>();
        services.AddScoped<IPipelineStage, AttachmentExtractStage>();
        services.AddScoped<IPipelineStage, AttachmentResolveStage>();
        services.AddScoped<IPipelineStage, DocumentLlmExtractStage>();
        services.AddCandidates();
        services.TryAddSingleton<ILlmProviderRouter, UnconfiguredLlmProviderRouter>();
        services.AddSingleton<PipelineRunner>();
        return services;
    }
}
