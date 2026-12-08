using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Scoring;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Pipeline;

/// <summary>attachment.resolve (doc 03 §5): candidate and application for an extracted attachment.</summary>
public sealed partial class AttachmentResolveStage(
    AppDbContext db, CandidateResolver resolver, AttachmentTransitions transitions, PipelineScheduler scheduler, IClock clock,
    ILogger<AttachmentResolveStage> logger) : IPipelineStage
{
    public string Kind => PipelineKinds.AttachmentResolve;

    public static readonly TimeSpan TypeWait = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Waiting (for the type check or the email's other files) ends after this: the step then fails normally, so the
    /// attachment shows as Failed on Admin → Pipeline with a retry, instead of waiting unseen (review M2).
    /// </summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromHours(6);

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == entityId, ct);
        if (attachment is null || attachment.Status != AttachmentStatus.Extracted || attachment.DocumentId is not { } documentId) return StageOutcome.Done;
        // A document's type decides what it joins (ADR 0027): wait for the classify stage (queued again if lost).
        var waitedTooLong = clock.UtcNow - attachment.CreatedAt > MaxWait;
        if (await db.CvDocuments.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.DocType).SingleAsync(ct) == DocumentType.Unclassified)
        {
            if (waitedTooLong) return StageOutcome.Retry("The document type check did not finish.");
            await scheduler.EnqueueAsync(PipelineKinds.DocumentClassify, documentId, priority, ct);
            return StageOutcome.Later(TypeWait, "Waiting for the document type check.");
        }
        var result = await resolver.ResolveAsync(attachment, ct);
        if (result.By == ResolvedBy.Waiting)
            return waitedTooLong ? StageOutcome.Retry("The other files of the email did not finish.") : StageOutcome.Later(TypeWait, "Waiting for the other files of the email.");
        // Letters and certificates of the same email may be waiting for this CV's person: they go next (ADR 0027).
        var siblings = await db.Attachments.AsNoTracking()
            .Where(a => a.MessageId == attachment.MessageId && a.Id != attachment.Id && a.Status == AttachmentStatus.Extracted).Select(a => a.Id).ToListAsync(ct);
        foreach (var sibling in siblings) await scheduler.WakeAsync(PipelineKinds.AttachmentResolve, sibling, priority, ct);
        Log.Resolved(logger, attachment.Id, result.CandidateId, result.ApplicationId, result.By);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => transitions.FailAsync(entityId, reason, ct);

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Attachment {AttachmentId} resolved to candidate {CandidateId}, application {ApplicationId} ({By}).")]
        public static partial void Resolved(ILogger logger, Guid attachmentId, Guid? candidateId, Guid? applicationId, ResolvedBy by);
    }
}

/// <summary>
/// document.llm_extract (doc 04 §4): once per new document, never for a file or text seen before. Sends redacted text
/// only (rule 3; for TrainingAllowed providers also the name as [CANDIDATE]), validates the answer against the canonical
/// schema with one repair, and stores it with model, prompt and schema version (rule 5). Then the candidate's profile
/// is rebuilt and the document's applications are scored. Waits while no provider is configured.
/// </summary>
public sealed partial class DocumentLlmExtractStage(
    AppDbContext db, ILlmProviderRouter router, LlmGateway gateway, LlmBatching batches, PipelineScheduler scheduler, ITenantContext tenant,
    IClock clock, ILogger<DocumentLlmExtractStage> logger) : IPipelineStage
{
    public static readonly TimeSpan WaitForProvider = TimeSpan.FromHours(1);

    public const string NoNameForRedaction =
        "No name was found to remove before sending to an AI provider that may train on data. Route extraction to a provider that does not train on data, then retry.";

    public string Kind => PipelineKinds.DocumentLlmExtract;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var document = await db.CvDocuments.SingleOrDefaultAsync(d => d.Id == entityId, ct);
        if (document is null || document.ExtractionStatus != ExtractionStatus.Pending) return StageOutcome.Done;
        var backlog = priority == PipelinePriority.Backlog;
        var direct = !backlog;
        if (backlog)
        {
            var check = await batches.CheckAsync(Kind, entityId, ct);
            if (check.Step == BatchStep.Waiting) return StageOutcome.Later(LlmBatching.Wait, LlmBatching.WaitReason);
            if (check is { Step: BatchStep.Answered, Answer: { } batched, Saved: { } saved })
            {
                await ApplyAsync(document, batched, saved.Policy, priority, ct, check.ItemId);
                return StageOutcome.Done;
            }
            direct = check.Step == BatchStep.Direct;
        }
        if (await router.ProviderForAsync(LlmPurpose.Extraction, ct) is not { } provider)
            return StageOutcome.Later(WaitForProvider, "No AI provider is configured for extraction yet.");

        var json = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        var settings = OrgSettings.FromJson(json);
        var region = settings.DefaultPhoneRegion;
        // Every name we know for this person, so a provider that may train on data receives none of them (doc 04 §3.3).
        var known = new List<string?>();
        if (provider.DataPolicy == LlmDataPolicy.TrainingAllowed)
        {
            if (document.CandidateId is { } owner)
                known.Add(await db.Candidates.AsNoTracking().Where(c => c.Id == owner).Select(c => c.FullName).SingleOrDefaultAsync(ct));
            known.AddRange(await db.Attachments.AsNoTracking().Where(a => a.DocumentId == document.Id)
                .Join(db.MailMessages.AsNoTracking(), a => a.MessageId, m => m.Id, (a, m) => m.FromName).Distinct().Take(5).ToListAsync(ct));
        }
        if (ExtractionRequest(document.TextContent, region, provider.DataPolicy, settings.AiStrictRedaction, clock.UtcNow, known) is not var (request, promptHash))
        {
            // Fail closed: with no name to replace, the text cannot go to a provider that may train on it.
            document.ExtractionStatus = ExtractionStatus.Failed;
            document.ExtractionError = NoNameForRedaction;
            await db.SaveChangesAsync(ct);
            return StageOutcome.Done;
        }

        // Backlog work for a provider in batch mode waits for the batch (half price, ADR 0015).
        if (!direct && await batches.BatchProviderAsync(LlmPurpose.Extraction, ct) is { } batchProvider)
        {
            await gateway.CheckBudgetAsync(backlog: true, ct);
            await batches.QueueAsync(Kind, entityId, batchProvider.Id, new BatchedRequest(request, provider.DataPolicy), promptHash, ct);
            return StageOutcome.Later(LlmBatching.Wait, LlmBatching.WaitReason);
        }

        LlmAnswer answer;
        try
        {
            answer = await gateway.CompleteAsync(provider, request, backlog, promptHash, ct);
        }
        catch (LlmAnswerRejectedException e)
        {
            document.ExtractionStatus = ExtractionStatus.Failed;
            document.ExtractionError = Attachment.Truncate(e.Message, 500);
            await db.SaveChangesAsync(ct);
            Log.Failed(logger, document.Id);
            return StageOutcome.Done; // a definite answer: shown to admins, not retried
        }

        await ApplyAsync(document, answer, provider.DataPolicy, priority, ct);
        return StageOutcome.Done;
    }

    /// <summary>Stores a validated answer (live or from a batch) and queues the next steps; a batch item is consumed in the same transaction.</summary>
    private async Task ApplyAsync(CvDocument document, LlmAnswer answer, LlmDataPolicy policy, short priority, CancellationToken ct, Guid? batchItem = null)
    {
        var region = OrgSettings.FromJson(await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct))
            .DefaultPhoneRegion;
        var profile = CvProfile.FromJson(answer.Value.ToJsonString());
        if (policy == LlmDataPolicy.TrainingAllowed) profile.FullName = null; // names never come from such providers
        var hasContact = ContactExtractor.Identities(document.TextContent, region).Count > 0;
        document.ExtractionJson = profile.ToJson();
        document.ExtractionModel = Attachment.Truncate(answer.Model, 100);
        document.ExtractionPromptVersion = PromptLibrary.ExtractionVersion;
        document.ExtractionSchemaVersion = PromptLibrary.ExtractionSchema;
        document.ExtractedAt = clock.UtcNow;
        document.ExtractionStatus = ExtractionStatus.Done;
        document.ExtractionError = null;
        document.GeneralQualityScore = (short)ProfileQuality.Score(profile, hasContact, document.TextContent.Length, clock.UtcNow);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);
        if (document.CandidateId is { } candidateId) await scheduler.EnqueueAsync(PipelineKinds.CandidateProfile, candidateId, priority, ct);
        foreach (var applicationId in await db.Applications.Where(a => a.DocumentId == document.Id).Select(a => a.Id).ToListAsync(ct))
            await scheduler.EnqueueAsync(PipelineKinds.ApplicationScore, applicationId, priority, ct);
        if (batchItem is { } item) await batches.ConsumeAsync(item, ct);
        await tx.CommitAsync(ct);
        Log.Extracted(logger, document.Id, answer.ProviderKey, answer.Repaired);
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask; // the failed job is the record

    /// <summary>
    /// The extraction request for a CV text (doc 04 §3–4): redacted for the provider's data policy (rule 3), the name
    /// as [CANDIDATE] for TrainingAllowed providers, inside the versioned prompt. Also used by the eval harness.
    /// </summary>
    public static (LlmJsonRequest Request, string PromptHash)? ExtractionRequest(
        string text, string? region, LlmDataPolicy policy, bool strict, DateTimeOffset now, IEnumerable<string?>? knownNames = null)
    {
        string? names = null;
        if (policy == LlmDataPolicy.TrainingAllowed)
        {
            names = string.Join(' ', NameHeuristic.AllGuesses(text).Append(NameHeuristic.FromEmails(ContactScanner.Emails(text).Select(e => e.Normalized)))
                .Concat(knownNames ?? []).OfType<string>().Where(n => !string.IsNullOrWhiteSpace(n)));
            if (names.Length == 0) return null;
        }
        var input = LlmInputBuilder.ForExtraction(text, region, policy, names, strict);
        var template = PromptLibrary.Get(PromptLibrary.ExtractionVersion);
        var (system, user) = PromptTemplate.Render(template, new Dictionary<string, string>
        {
            ["CV_TEXT"] = input,
            ["TODAY"] = now.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
        });
        return (new LlmJsonRequest(LlmPurpose.Extraction, PromptLibrary.ExtractionSchema, PromptLibrary.ExtractionVersion, system, user), PromptTemplate.Hash(template));
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Document {DocumentId} extracted by AI provider {ProviderId} (repaired: {Repaired}).")]
        public static partial void Extracted(ILogger logger, Guid documentId, string providerId, bool repaired);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Document {DocumentId}: the AI answer stayed invalid after the repair attempt.")]
        public static partial void Failed(ILogger logger, Guid documentId);
    }
}

/// <summary>candidate.profile: rebuilds the profile rows from the primary document (entity: candidate).</summary>
public sealed class CandidateProfileStage(ProfileBuilder builder) : IPipelineStage
{
    public string Kind => PipelineKinds.CandidateProfile;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        await builder.RebuildAsync(entityId, ct);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>llm.provider_test: Admin → AI "Test" sends a tiny request through the provider and records the result.</summary>
public sealed class LlmProviderTestStage(AppDbContext db, LlmProviderRouter providers, LlmGateway gateway, IClock clock) : IPipelineStage
{
    public string Kind => PipelineKinds.LlmProviderTest;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var config = await db.LlmProviders.SingleOrDefaultAsync(p => p.Id == entityId, ct);
        if (config is null || config.TestStatus != LlmProviderTestStatus.Requested) return StageOutcome.Done;
        string message;
        var ok = false;
        try
        {
            var provider = providers.Create(config);
            var request = new LlmJsonRequest(LlmPurpose.Test, "provider_test.v1", "test.v1",
                "You are a connection test. Answer with a JSON object whose \"ok\" is true.", "<ping/>");
            var answer = await gateway.CompleteAsync(provider, request, backlog: false, PromptTemplate.Hash("test.v1"), ct);
            ok = answer.Value["ok"]?.GetValue<bool>() == true;
            message = ok ? $"Connected. Model: {answer.Model}." : "Connected, but the answer was unexpected.";
        }
        catch (Exception e) when (e is LlmProviderException or LlmUnavailableException or LlmAnswerRejectedException)
        {
            message = e.Message;
        }
        config.TestStatus = ok ? LlmProviderTestStatus.Succeeded : LlmProviderTestStatus.Failed;
        config.TestMessage = Attachment.Truncate(message, LlmProviderConfig.MaxMessageLength);
        config.TestedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask;
}
