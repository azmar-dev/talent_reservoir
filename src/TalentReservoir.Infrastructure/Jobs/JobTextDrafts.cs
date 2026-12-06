using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Scoring;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.Infrastructure.Jobs;

/// <summary>
/// "Write with AI" on the job form (ADR 0024): drafts a description and requirements from the job's basic fields,
/// redacted under the provider's data policy. Rule 4 is in the prompt: requirements never ask for a protected
/// attribute. The answer is a draft for the person to edit (rule 5); the model and prompt version are kept with it.
/// </summary>
public sealed class JobTextDraftStage(AppDbContext db, ITenantContext tenant, ILlmProviderRouter router, LlmGateway gateway, IClock clock) : IPipelineStage
{
    public const string PromptVersion = "job_writing.v2";
    public const string Schema = "job_text.v2";
    public const string TryAgain = "The AI could not write a draft just now. Try again, or write it yourself.";
    public string Kind => PipelineKinds.JobTextDraft;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var draft = await db.JobTextDrafts.AsNoTracking().SingleOrDefaultAsync(d => d.Id == entityId, ct);
        if (draft is null || draft.Status != JobTextDraftStatus.Pending) return StageOutcome.Done;
        // A person is waiting: every failure answers at once, and nothing is written for a form that gave up.
        if (clock.UtcNow - draft.CreatedAt > JobTextDraft.MaxWait)
            return await FailAsync(entityId, "The request waited too long. Try again.", ct);
        try
        {
            var provider = await router.ProviderForAsync(LlmPurpose.JobWriting, ct) ?? await router.ProviderForAsync(LlmPurpose.PostWriting, ct);
            if (provider is null)
                return await FailAsync(entityId, "No AI provider is set up for job writing (Administration → AI → Routing).", ct);
            var settingsJson = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
            var (request, hash) = Request(draft, OrgSettings.FromJson(settingsJson), provider.DataPolicy);
            var answer = await gateway.CompleteAsync(provider, request, backlog: false, hash, ct);
            var (descriptionMd, requirementsMd) = Compose(answer.Value);
            var (description, droppedA) = WithoutProtected(descriptionMd);
            var (requirements, droppedB) = WithoutProtected(requirementsMd);
            // Only while still pending: a second run after a lost lease does not overwrite (review L2).
            await db.JobTextDrafts.Where(d => d.Id == entityId && d.Status == JobTextDraftStatus.Pending).ExecuteUpdateAsync(u => u
                .SetProperty(d => d.DescriptionMd, description)
                .SetProperty(d => d.RequirementsMd, requirements)
                .SetProperty(d => d.RemovedLines, droppedA + droppedB)
                .SetProperty(d => d.Model, answer.Model)
                .SetProperty(d => d.PromptVersion, PromptVersion)
                .SetProperty(d => d.Status, JobTextDraftStatus.Ready)
                .SetProperty(d => d.UpdatedAt, clock.UtcNow), ct);
            return StageOutcome.Done;
        }
        catch (LlmBudgetExceededException)
        {
            return await FailAsync(entityId, "The monthly AI budget is spent. An administrator can raise it (Administration → AI).", ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return await FailAsync(entityId, TryAgain, ct);
        }
    }

    /// <summary>
    /// Builds the Markdown from the answer's parts (job_text.v2), so the layout never depends on the model: models
    /// asked for Markdown inside a JSON string left out line breaks, wrote "&lt;br&gt;" or repeated the requirements.
    /// </summary>
    public static (string DescriptionMd, string RequirementsMd) Compose(System.Text.Json.Nodes.JsonNode answer)
    {
        string Text(string name) => Clean(answer[name]?.GetValue<string>());
        List<string> Items(string name) => (answer[name] as System.Text.Json.Nodes.JsonArray ?? [])
            .Select(n => Clean(n?.GetValue<string>())).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var heading = Text("responsibilitiesHeading");
        var label = Text("niceToHaveLabel");
        var duties = Items("responsibilities");
        var essential = Items("requirements");
        var extra = Items("niceToHave").Where(x => !essential.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();

        var description = new System.Text.StringBuilder(Text("summary"));
        if (duties.Count > 0)
        {
            description.Append("\n\n## ").Append(heading.Length > 0 ? heading : "Responsibilities").Append('\n');
            description.Append(string.Join("\n", duties.Select(d => "- " + d)));
        }
        var nice = label.Length > 0 ? label : "nice to have";
        var requirements = essential.Select(r => "- " + r).Concat(extra.Select(r => $"- {r} ({nice})"));
        return (description.ToString().Trim(), string.Join("\n", requirements));
    }

    /// <summary>One line of plain text: leading bullets or numbers, HTML breaks and Markdown markers are removed.</summary>
    private static string Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = System.Text.RegularExpressions.Regex.Replace(value, @"<\s*br\s*/?\s*>|[\r\n\t]+", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"^\s*(?:[-*•·]+|\d{1,2}[.)]|#+)\s*", "");
        text = text.Replace("**", "", StringComparison.Ordinal);
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s{2,}", " ").Trim();
    }

    /// <summary>
    /// Rule 4 is in the prompt; this checks the answer too. A line naming a protected attribute (age, gender,
    /// nationality…) is left out, and the count is shown so the person knows.
    /// </summary>
    public static (string Text, int Removed) WithoutProtected(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var kept = lines.Where(l => ProtectedAttributes.FindTerm(l) is null).ToList();
        return (string.Join("\n", kept).Trim(), lines.Length - kept.Count);
    }

    public static (LlmJsonRequest Request, string Hash) Request(JobTextDraft draft, OrgSettings settings, LlmDataPolicy policy)
    {
        var template = PromptLibrary.Get(PromptVersion);
        string Clean(string? value, int max) => value is null ? "" : LlmInputBuilder.ForPolicy(value, settings.DefaultPhoneRegion, policy, null, settings.AiStrictRedaction, max);
        var (system, user) = PromptTemplate.Render(template, new Dictionary<string, string>
        {
            ["JOB_TITLE"] = Clean(draft.Title, 200),
            ["DEPARTMENT"] = Clean(draft.Department, 100),
            ["LOCATION"] = Clean(draft.Location, 100),
            ["EMPLOYMENT_TYPE"] = draft.EmploymentType?.ToString() ?? "",
            ["SENIORITY"] = draft.Seniority?.ToString() ?? "",
            ["LANGUAGE"] = PostRules.LanguageName(draft.Language), // repeated after the job: some models ignore it in the system part
        });
        system = system.Replace("{{LANGUAGE}}", PostRules.LanguageName(draft.Language), StringComparison.Ordinal);
        return (new LlmJsonRequest(LlmPurpose.JobWriting, Schema, PromptVersion, system, user), PromptTemplate.Hash(template));
    }

    private async Task<StageOutcome> FailAsync(Guid id, string error, CancellationToken ct)
    {
        await db.JobTextDrafts.Where(d => d.Id == id && d.Status == JobTextDraftStatus.Pending).ExecuteUpdateAsync(u => u
            .SetProperty(d => d.Status, JobTextDraftStatus.Failed)
            .SetProperty(d => d.Error, error)
            .SetProperty(d => d.UpdatedAt, clock.UtcNow), ct);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) =>
        db.JobTextDrafts.Where(d => d.Id == entityId && d.Status == JobTextDraftStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, JobTextDraftStatus.Failed)
                .SetProperty(d => d.Error, TryAgain), ct);
}
