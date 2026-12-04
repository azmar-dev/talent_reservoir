using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Pipeline;

/// <summary>attachment.resolve (doc 03 §5): candidate and application for an extracted attachment.</summary>
public sealed partial class AttachmentResolveStage(
    AppDbContext db, CandidateResolver resolver, AttachmentTransitions transitions, ILogger<AttachmentResolveStage> logger) : IPipelineStage
{
    public string Kind => PipelineKinds.AttachmentResolve;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == entityId, ct);
        if (attachment is null || attachment.Status != AttachmentStatus.Extracted || attachment.DocumentId is null) return StageOutcome.Done;
        var result = await resolver.ResolveAsync(attachment, ct);
        Log.Resolved(logger, attachment.Id, result.CandidateId, result.ApplicationId, result.By);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => transitions.FailAsync(entityId, reason, ct);

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Attachment {AttachmentId} resolved to candidate {CandidateId}, application {ApplicationId} ({By}).")]
        public static partial void Resolved(ILogger logger, Guid attachmentId, Guid candidateId, Guid applicationId, ResolvedBy by);
    }
}

/// <summary>
/// document.llm_extract (doc 04 §4): once per new document, never for a file or text seen before. Sends redacted text
/// only (rule 3) and stores the answer with model, prompt and schema version (rule 5). Phase 6 adds validation and the
/// profile tables; while no provider is configured the job waits without using up attempts.
/// </summary>
public sealed partial class DocumentLlmExtractStage(
    AppDbContext db, ILlmProviderRouter router, ITenantContext tenant, IClock clock, ILogger<DocumentLlmExtractStage> logger) : IPipelineStage
{
    public static readonly TimeSpan WaitForProvider = TimeSpan.FromHours(1);

    public string Kind => PipelineKinds.DocumentLlmExtract;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var document = await db.CvDocuments.SingleOrDefaultAsync(d => d.Id == entityId, ct);
        if (document is null || document.ExtractedAt is not null) return StageOutcome.Done;
        if (router.ProviderFor(LlmPurpose.Extraction) is not { } provider)
            return StageOutcome.Later(WaitForProvider, "No AI provider is configured for extraction yet.");

        var json = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        var input = LlmInputBuilder.ForExtraction(document.TextContent, OrgSettings.FromJson(json).DefaultPhoneRegion, provider.DataPolicy);
        var request = new LlmJsonRequest(LlmPurpose.Extraction, PromptLibrary.ExtractionSchema, PromptLibrary.ExtractionVersion,
            PromptLibrary.Get(PromptLibrary.ExtractionVersion), input);
        var result = await provider.CompleteJsonAsync<System.Text.Json.JsonElement>(request, ct); // LlmUnavailableException → retry

        document.ExtractionJson = result.Value.GetRawText();
        document.ExtractionModel = Attachment.Truncate(result.Model, 100);
        document.ExtractionPromptVersion = PromptLibrary.ExtractionVersion;
        document.ExtractionSchemaVersion = PromptLibrary.ExtractionSchema;
        document.ExtractedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        Log.Extracted(logger, document.Id, provider.Id);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask; // the failed job is the record

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Document {DocumentId} extracted by AI provider {ProviderId}.")]
        public static partial void Extracted(ILogger logger, Guid documentId, string providerId);
    }
}
