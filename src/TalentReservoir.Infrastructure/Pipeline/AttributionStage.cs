using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Pipeline;

/// <summary>The jobs offered to the model for one email, under short ids it cannot confuse with anything else.</summary>
public sealed record AttributionChoice(string Ref, Guid JobId, string Title, string? Code, string? Department, DateTimeOffset? Opens, DateTimeOffset? Closes, bool Legacy);

/// <summary>
/// application.attribute (doc 03 §7, ADR 0015): asks the attribution provider which job an unassigned historical
/// application was sent for. Redacted text only (rule 3): subject and snippet without contact details (and without
/// names for providers that may train on data), the candidate's headline, target roles and recent titles, the
/// received date and the jobs open around it. At ≥ <see cref="AutoApply"/> the application is assigned (Inferred);
/// below, the job is kept as a suggestion for a person. Model, prompt version and reason are stored (rule 5); the
/// AI never rejects anyone (rule 5) and protected attributes are never sent as criteria (rule 4).
/// </summary>
public sealed partial class ApplicationAttributeStage(
    AppDbContext db, ILlmProviderRouter router, LlmGateway gateway, LlmBatching batches, CandidateWorkspace workspace, ITenantContext tenant,
    IClock clock, ILogger<ApplicationAttributeStage> logger) : IPipelineStage
{
    public const float AutoApply = 0.8f;
    public const int MaxJobs = 40;
    public const int MaxSnippetChars = 1_500;
    public const int MaxTitles = 5;
    public static readonly TimeSpan Window = TimeSpan.FromDays(45);
    public static readonly TimeSpan WaitForProvider = TimeSpan.FromHours(1);
    public const string Version = "attribution.v1";
    public const string Schema = "job_attribution.v1";

    public string Kind => PipelineKinds.ApplicationAttribute;

    private static readonly JsonSerializerOptions ContextJson = new(JsonSerializerDefaults.Web);

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var app = await db.Applications.AsNoTracking().SingleOrDefaultAsync(a => a.Id == entityId, ct);
        if (app is null || app.JobId is not null || app.AttributionPromptVersion is not null) return StageOutcome.Done;
        var backlog = priority == PipelinePriority.Backlog;
        var direct = !backlog;
        if (backlog)
        {
            var check = await batches.CheckAsync(Kind, entityId, ct);
            if (check.Step == BatchStep.Waiting) return StageOutcome.Later(LlmBatching.Wait, LlmBatching.WaitReason);
            if (check is { Step: BatchStep.Answered, Answer: { } batched, Saved.Context: { } context, ItemId: { } item }
                && context.Deserialize<List<AttributionChoice>>(ContextJson) is { } saved)
            {
                await ApplyAsync(entityId, batched.Value, batched.Model, saved, ct);
                await batches.ConsumeAsync(item, ct);
                return StageOutcome.Done;
            }
            if (check.ItemId is { } unusable) await batches.ConsumeAsync(unusable, ct); // answered but unreadable: ask directly
            direct = check.Step is BatchStep.Direct or BatchStep.Answered;
        }
        if (await router.ProviderForAsync(LlmPurpose.Attribution, ct) is not { } provider)
            return StageOutcome.Later(WaitForProvider, "No AI provider is configured for attribution yet.");

        var prepared = await PrepareAsync(app, provider.DataPolicy, ct);
        if (prepared is null)
        {
            await RecordAsync(entityId, null, null, null, "No job was open around the date this email was received.", ct);
            return StageOutcome.Done;
        }
        var (request, promptHash, choices) = prepared.Value;
        if (!direct && await batches.BatchProviderAsync(LlmPurpose.Attribution, ct) is { } batchProvider)
        {
            await gateway.CheckBudgetAsync(backlog: true, ct);
            var context = JsonSerializer.SerializeToNode(choices, ContextJson);
            await batches.QueueAsync(Kind, entityId, batchProvider.Id, new BatchedRequest(request, provider.DataPolicy, context), promptHash, ct);
            return StageOutcome.Later(LlmBatching.Wait, LlmBatching.WaitReason);
        }
        LlmAnswer answer;
        try
        {
            answer = await gateway.CompleteAsync(provider, request, backlog: true, promptHash, ct);
        }
        catch (LlmAnswerRejectedException)
        {
            await RecordAsync(entityId, null, null, null, "The AI answer did not match the expected format.", ct);
            return StageOutcome.Done;
        }
        await ApplyAsync(entityId, answer.Value, answer.Model, choices, ct);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The request for one application, or null when no job was open around its date (nothing to choose from).</summary>
    public async Task<(LlmJsonRequest Request, string PromptHash, List<AttributionChoice> Choices)?> PrepareAsync(
        JobApplication app, LlmDataPolicy policy, CancellationToken ct)
    {
        var message = await db.MailMessages.AsNoTracking().Where(m => m.Id == app.MessageId)
            .Select(m => new { m.Subject, m.BodyTextSnippet, m.FromName, m.FromAddress, m.ReceivedAt }).SingleAsync(ct);
        var candidate = await db.Candidates.AsNoTracking().Where(c => c.Id == app.CandidateId).Select(c => new { c.FullName, c.Headline }).SingleAsync(ct);
        var titles = await db.CandidateExperience.AsNoTracking().Where(x => x.CandidateId == app.CandidateId).OrderBy(x => x.Ordinal)
            .Select(x => x.Title).Take(MaxTitles).ToListAsync(ct);
        var extraction = await db.CvDocuments.AsNoTracking().Where(d => d.Id == app.DocumentId).Select(d => d.ExtractionJson).SingleOrDefaultAsync(ct);
        var targetRoles = extraction is null ? [] : CvProfile.FromJson(extraction).TargetRoles.Take(MaxTitles).ToList();

        var choices = await ChoicesAsync(message.ReceivedAt, ct);
        if (choices.Count == 0) return null;

        var settings = OrgSettings.FromJson(await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct));
        string? names = null;
        if (policy == LlmDataPolicy.TrainingAllowed)
        {
            // Every name we can find: the profile name is never kept for such providers, so emails and the CV text help (review M2).
            var emails = await db.CandidateIdentifiers.AsNoTracking().Where(i => i.CandidateId == app.CandidateId && i.Kind == IdentifierKind.Email)
                .Select(i => i.ValueNormalized).Take(5).ToListAsync(ct);
            if (message.FromAddress is { } from) emails.Add(from);
            var text = await db.CvDocuments.AsNoTracking().Where(d => d.Id == app.DocumentId).Select(d => d.TextContent).SingleOrDefaultAsync(ct);
            names = string.Join(' ', new[] { candidate.FullName, message.FromName, NameHeuristic.FromEmails(emails) }
                .Concat(text is null ? [] : NameHeuristic.AllGuesses(text)).OfType<string>().Where(n => !string.IsNullOrWhiteSpace(n)));
        }
        string Clean(string? text, int max) => text is null ? "" : LlmInputBuilder.ForPolicy(text, settings.DefaultPhoneRegion, policy, names, settings.AiStrictRedaction, max);

        var jobs = new JsonArray([.. choices.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Ref,
            ["title"] = c.Title,
            ["code"] = c.Code,
            ["department"] = c.Department,
            ["open"] = $"{Month(c.Opens)} to {Month(c.Closes)}",
            ["legacy"] = c.Legacy,
        })]);
        var template = PromptLibrary.Get(Version);
        var (system, user) = PromptTemplate.Render(template, new Dictionary<string, string>
        {
            ["RECEIVED_DATE"] = message.ReceivedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["SUBJECT"] = Clean(message.Subject, 300),
            ["BODY_SNIPPET_REDACTED"] = Clean(message.BodyTextSnippet, MaxSnippetChars),
            ["HEADLINE"] = Clean(candidate.Headline, 200),
            ["TARGET_ROLES"] = Clean(string.Join("; ", targetRoles), 300),
            ["RECENT_TITLES"] = Clean(string.Join("; ", titles), 400),
            ["JOBS_JSON"] = jobs.ToJsonString(),
        });
        return (new LlmJsonRequest(LlmPurpose.Attribution, Schema, Version, system, user), PromptTemplate.Hash(template), choices);
    }

    private static string Month(DateTimeOffset? at) => at?.ToString("yyyy-MM", CultureInfo.InvariantCulture) ?? "open-ended";

    /// <summary>Jobs that could have been applied to then: open, closed or legacy, around the received date, nearest first.</summary>
    public async Task<List<AttributionChoice>> ChoicesAsync(DateTimeOffset received, CancellationToken ct)
    {
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.Status != JobStatus.Archived && j.Status != JobStatus.Draft)
            .Select(j => new { j.Id, j.Title, j.Code, j.Department, j.OpensAt, j.ClosesAt, j.CreatedAt, j.IsLegacy }).ToListAsync(ct);
        return [.. jobs
            .Select(j => new { j, From = (j.OpensAt ?? j.CreatedAt) - Window, To = (j.ClosesAt ?? clock.UtcNow) + Window })
            .Where(x => received >= x.From && received <= x.To)
            .OrderBy(x => Math.Abs((received - (x.j.OpensAt ?? x.j.CreatedAt)).TotalDays))
            .Take(MaxJobs)
            .Select((x, i) => new AttributionChoice($"J{i + 1}", x.j.Id, x.j.Title, x.j.Code, x.j.Department, x.j.OpensAt ?? x.j.CreatedAt, x.j.ClosesAt, x.j.IsLegacy))];
    }

    /// <summary>Applies a validated answer (also used for batch results, ADR 0015).</summary>
    public async Task ApplyAsync(Guid applicationId, JsonObject answer, string model, IReadOnlyList<AttributionChoice> choices, CancellationToken ct)
    {
        var reference = answer["job_id"]?.GetValueKind() == JsonValueKind.String ? answer["job_id"]!.GetValue<string>() : null;
        var choice = choices.FirstOrDefault(c => string.Equals(c.Ref, reference, StringComparison.Ordinal)); // an invented id counts as none
        var confidence = (float)Math.Clamp(answer["confidence"]?.GetValue<double>() ?? 0, 0, 1);
        var reason = answer["reason"]?.GetValue<string>();
        if (choice is not null && confidence >= AutoApply)
        {
            var (error, resultId) = await workspace.AssignAsync(applicationId, choice.JobId, ct, Attribution.Inferred, confidence);
            if (error == WorkspaceError.None && resultId is { } id)
            {
                await RecordAsync(id, null, confidence, model, reason, ct);
                Log.Attributed(logger, applicationId, choice.JobId, confidence);
                return;
            }
        }
        await RecordAsync(applicationId, choice?.JobId, choice is null ? null : confidence, model, reason, ct);
        Log.Suggested(logger, applicationId, choice is not null, confidence);
    }

    private async Task RecordAsync(Guid applicationId, Guid? suggested, float? confidence, string? model, string? reason, CancellationToken ct)
    {
        var app = await db.Applications.SingleOrDefaultAsync(a => a.Id == applicationId, ct);
        if (app is null) return;
        if (app.JobId is null)
        {
            app.SuggestedJobId = suggested;
            app.AttributionConfidence = confidence;
        }
        app.AttributionModel = model is null ? null : Truncate(model, 100);
        app.AttributionPromptVersion = Version;
        app.AttributionReason = reason is null ? null : Truncate(reason, JobApplication.MaxAttributionReasonLength);
        app.UpdatedAt = clock.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Assigned by a person meanwhile: their decision stands.
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Application {ApplicationId} attributed to job {JobId} by AI (confidence {Confidence}).")]
        public static partial void Attributed(ILogger logger, Guid applicationId, Guid jobId, float confidence);

        [LoggerMessage(Level = LogLevel.Information, Message = "Application {ApplicationId}: AI attribution left for a person (suggestion: {HasSuggestion}, confidence {Confidence}).")]
        public static partial void Suggested(ILogger logger, Guid applicationId, bool hasSuggestion, float confidence);
    }
}
