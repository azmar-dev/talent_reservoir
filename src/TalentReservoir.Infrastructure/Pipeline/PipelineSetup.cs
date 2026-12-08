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
        // The nightly file lifecycle pass (doc 03 §8) and branding object sweep: Worker only, like the stages they queue.
        services.AddScoped<MediaOrphanSweep>();
        services.AddScoped<Files.FileOrphanSweep>();
        services.AddScoped<Files.FileLifecycleDue>();
        services.AddScoped<Files.FileLifecycleSweep>();
        services.AddScoped<AttachmentTransitions>();
        services.AddScoped<IPipelineStage, MessageAttachmentsStage>();
        services.AddScoped<IPipelineStage, AttachmentFetchStage>();
        services.AddScoped<IPipelineStage, AttachmentScanStage>();
        services.AddScoped<IPipelineStage, AttachmentExtractStage>();
        services.AddScoped<IPipelineStage, AttachmentResolveStage>();
        services.AddScoped<IPipelineStage, DocumentClassifyStage>();
        services.AddScoped<IPipelineStage, DocumentLlmExtractStage>();
        services.AddCandidates();
        services.AddScoped<IPipelineStage, CandidateProfileStage>();
        services.AddScoped<IPipelineStage, LlmProviderTestStage>();
        services.AddScoped<IPipelineStage, Jobs.JobTextDraftStage>();
        services.AddScoped<IPipelineStage, Search.SearchReindexStage>();
        services.AddScoped<IPipelineStage, Search.SearchRebuildAllStage>();
        services.AddScoped<IPipelineStage, Scoring.ApplicationScoreStage>();
        services.AddScoped<IPipelineStage, Scoring.JobRescoreStage>();
        services.AddScoped<IPipelineStage, ApplicationAttributeStage>();
        services.AddScoped<IPipelineStage, ErasureFilesStage>();
        services.TryAddScoped<Scoring.ApplicationScorer>();
        services.AddLlm();
        services.AddSingleton<PipelineRunner>();
        return services;
    }
}
