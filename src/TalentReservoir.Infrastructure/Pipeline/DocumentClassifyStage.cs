using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Pipeline;

/// <summary>
/// Is this document a CV (ADR 0027)? The local rules guess first; a quick AI check on the start of the text, with
/// contacts redacted, confirms or corrects it. Providers that may train on data are never asked (the check does not
/// need names, and a wrong name guess would leak the real one, review M1). Without a provider, or when the check cannot
/// answer, the rules decide; a job that fails for good leaves the rules' guess too (review M2). Then the attachments waiting on this document are resolved; only a CV
/// gets the full AI extraction.
/// </summary>
public sealed partial class DocumentClassifyStage(
    AppDbContext db, ITenantContext tenant, ILlmProviderRouter router, LlmGateway gateway, PipelineScheduler scheduler, IClock clock,
    ILogger<DocumentClassifyStage> logger) : IPipelineStage
{
    public const string PromptVersion = "doc_classify.v2";
    public const string Schema = "doc_type.v1";

    /// <summary>The AI sees the start of the document only: enough to tell a CV from a letter or a quotation.</summary>
    public const int AiChars = 3000;

    /// <summary>A busy provider is waited for this long after the document was read, then the rules decide.</summary>
    public static readonly TimeSpan MaxWaitForAi = TimeSpan.FromMinutes(30);

    public string Kind => PipelineKinds.DocumentClassify;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var document = await db.CvDocuments.SingleOrDefaultAsync(d => d.Id == entityId, ct);
        if (document is null) return StageOutcome.Done;
        if (document.DocType != DocumentType.Unclassified)
        {
            await ReleaseAsync(document.Id, priority, ct);
            return StageOutcome.Done;
        }

        var (fileName, subject) = await FirstSeenAsync(document.Id, ct);
        var guess = DocumentClassifier.Classify(document.TextContent, fileName, subject);
        var (type, by) = (guess.Type, "rules");
        if (document.TextContent.Trim().Length >= 50
            && (await router.ProviderForAsync(LlmPurpose.Classification, ct) ?? await router.ProviderForAsync(LlmPurpose.Extraction, ct)) is { } provider)
        {
            var settings = OrgSettings.FromJson(await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct));
            (LlmJsonRequest Request, string Hash)? built;
            try { built = Request(document.TextContent, subject, guess.Type, settings, provider.DataPolicy); }
            catch (RegexMatchTimeoutException) { built = null; Log.RulesDecided(logger, document.Id, "RedactionTimeout"); } // not fully checked: not sent
            if (built is var (request, hash))
            {
                try
                {
                    var answer = await gateway.CompleteAsync(provider, request, priority == PipelinePriority.Backlog, hash, ct);
                    if (Parse(answer.Value["type"]?.GetValue<string>()) is { } decided) (type, by) = (decided, "ai:" + answer.Model);
                }
                catch (LlmUnavailableException e) when (clock.UtcNow - document.CreatedAt < MaxWaitForAi)
                {
                    return StageOutcome.Later(e.RetryAfter ?? TimeSpan.FromMinutes(2), "The AI provider is busy: the document type check waits.");
                }
                catch (Exception e) when (e is LlmUnavailableException or LlmBudgetExceededException or LlmAnswerRejectedException or LlmProviderException)
                {
                    var reason = e.GetType().Name;
                    Log.RulesDecided(logger, document.Id, reason); // the rules' guess stands
                }
            }
        }

        await SaveAsync(document, type, by, priority, ct);
        Log.Classified(logger, document.Id, type, by.StartsWith("ai:", StringComparison.Ordinal) ? "ai" : "rules", guess.Type);
        return StageOutcome.Done;
    }

    /// <summary>Failed for good: the local rules' guess stands, so the email's files are not held up forever.</summary>
    public async Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct)
    {
        var document = await db.CvDocuments.SingleOrDefaultAsync(d => d.Id == entityId, ct);
        if (document is null || document.DocType != DocumentType.Unclassified) return;
        DocumentType type;
        try
        {
            var (fileName, subject) = await FirstSeenAsync(document.Id, ct);
            type = DocumentClassifier.Classify(document.TextContent, fileName, subject).Type;
        }
        catch (RegexMatchTimeoutException) { type = DocumentType.Cv; } // never drop a file unseen: treat it as a CV
        await SaveAsync(document, type, "rules:fallback", PipelinePriority.Live, ct);
        Log.RulesDecided(logger, document.Id, "GaveUp");
    }

    /// <summary>The file name and email subject the document first came with.</summary>
    private async Task<(string? FileName, string? Subject)> FirstSeenAsync(Guid documentId, CancellationToken ct)
    {
        var first = await db.Attachments.AsNoTracking().Where(a => a.DocumentId == documentId).OrderBy(a => a.CreatedAt)
            .Join(db.MailMessages.AsNoTracking(), a => a.MessageId, m => m.Id, (a, m) => new { a.FileName, m.Subject })
            .FirstOrDefaultAsync(ct);
        return (first?.FileName, first?.Subject);
    }

    private async Task SaveAsync(CvDocument document, DocumentType type, string by, short priority, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        document.DocType = type;
        document.DocTypeBy = by.Length > CvDocument.MaxDocTypeByLength ? by[..CvDocument.MaxDocTypeByLength] : by;
        if (type == DocumentType.Cv)
        {
            await db.SaveChangesAsync(ct);
            if (document.ExtractionStatus == ExtractionStatus.Pending)
                await scheduler.EnqueueAsync(PipelineKinds.DocumentLlmExtract, document.Id, priority, ct); // the full AI reading: CVs only
        }
        else
        {
            if (document.ExtractionStatus == ExtractionStatus.Pending) document.ExtractionStatus = ExtractionStatus.Skipped;
            await db.SaveChangesAsync(ct);
        }
        await ReleaseAsync(document.Id, priority, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Every attachment of this document that waits for its type goes on to resolution.</summary>
    private async Task ReleaseAsync(Guid documentId, short priority, CancellationToken ct)
    {
        var waiting = await db.Attachments.AsNoTracking().Where(a => a.DocumentId == documentId && a.Status == AttachmentStatus.Extracted)
            .Select(a => a.Id).ToListAsync(ct);
        foreach (var id in waiting) await scheduler.WakeAsync(PipelineKinds.AttachmentResolve, id, priority, ct);
    }

    /// <summary>
    /// The request, or null when the text is not sent: never to a provider that may train on data. Certificates, letters
    /// and IDs are full of names, a name guess can miss the real one, and the type check does not need names; the rules
    /// decide there. Contacts are removed for every provider.
    /// </summary>
    /// <exception cref="RegexMatchTimeoutException">The text could not be fully checked: do not send it.</exception>
    public static (LlmJsonRequest Request, string Hash)? Request(string text, string? subject, DocumentType localGuess, OrgSettings settings, LlmDataPolicy policy)
    {
        if (policy == LlmDataPolicy.TrainingAllowed) return null;
        var input = LlmInputBuilder.ForPolicy(text, settings.DefaultPhoneRegion, policy, null, settings.AiStrictRedaction, AiChars);
        var template = PromptLibrary.Get(PromptVersion);
        // The subject gets the same redaction as the text (contacts out), and is kept short.
        var topic = LlmInputBuilder.ForPolicy(subject ?? "", settings.DefaultPhoneRegion, policy, null, settings.AiStrictRedaction, 300);
        var (system, user) = PromptTemplate.Render(template, new Dictionary<string, string> { ["TEXT"] = input, ["SUBJECT"] = topic });
        system = system.Replace("{{LOCAL_GUESS}}", Name(localGuess), StringComparison.Ordinal);
        return (new LlmJsonRequest(LlmPurpose.Classification, Schema, PromptVersion, system, user), PromptTemplate.Hash(template));
    }

    private static string Name(DocumentType type) => type switch
    {
        DocumentType.Cv => "cv",
        DocumentType.Business => "business",
        _ => "supporting",
    };

    private static DocumentType? Parse(string? value) => value switch
    {
        "cv" => DocumentType.Cv,
        "supporting" => DocumentType.Supporting,
        "business" => DocumentType.Business,
        _ => null,
    };

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Document {DocumentId} is {Type} (decided by {By}; local rules said {Guess}).")]
        public static partial void Classified(ILogger logger, Guid documentId, DocumentType type, string by, DocumentType guess);

        [LoggerMessage(Level = LogLevel.Information, Message = "Document {DocumentId}: the AI check could not answer ({Reason}); the local rules decide.")]
        public static partial void RulesDecided(ILogger logger, Guid documentId, string reason);
    }
}
