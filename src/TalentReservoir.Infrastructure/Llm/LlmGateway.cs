using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>A validated answer and where it came from (rule 5).</summary>
public sealed record LlmAnswer(JsonObject Value, string Model, string ProviderKey, string? SchemaHash, bool Repaired);

/// <summary>The answer still did not match the schema after the one repair attempt (doc 04 §4): the item is Failed.</summary>
public sealed class LlmAnswerRejectedException(string message) : Exception(message);

/// <summary>
/// Every LLM call goes through here (doc 04 §2–4): the monthly budget cap, the call, validation against the canonical
/// schema after null normalisation (ADR 0001), one repair attempt with the validation errors, and an llm_usage row
/// per call. Inputs must already be built by <see cref="LlmInputBuilder"/>.
/// </summary>
public sealed class LlmGateway(AppDbContext db, ITenantContext tenant, IClock clock)
{
    public const int MaxRepairOutputChars = 20_000;

    public async Task<LlmAnswer> CompleteAsync(ILlmProvider provider, LlmJsonRequest request, bool backlog, string promptHash, CancellationToken ct)
    {
        await CheckBudgetAsync(backlog, ct);
        var (answer, errors, raw) = await CallAsync(provider, request, backlog, promptHash, repair: false, ct);
        if (answer is not null) return answer;

        // One repair: the same request plus the invalid answer and what was wrong with it.
        var repair = request with
        {
            Input = request.Input + "\n\n<previous_answer>\n" + PromptTemplate.Contain(Cut(raw)) + "\n</previous_answer>\n<validation_errors>\n"
                    + string.Join('\n', errors) + "\n</validation_errors>\nReturn a corrected answer that matches the JSON schema exactly.",
        };
        var (repaired, again, _) = await CallAsync(provider, repair, backlog, promptHash, repair: true, ct);
        return repaired is not null ? repaired with { Repaired = true }
            : throw new LlmAnswerRejectedException($"The AI answer did not match the expected format after a repair attempt ({(again.Count > 0 ? again[0] : "unknown")}).");
    }

    private async Task<(LlmAnswer?, IReadOnlyList<string>, string?)> CallAsync(
        ILlmProvider provider, LlmJsonRequest request, bool backlog, string promptHash, bool repair, CancellationToken ct)
    {
        LlmResult<JsonElement> result;
        try
        {
            result = await provider.CompleteJsonAsync<JsonElement>(request, ct);
        }
        catch (LlmInvalidOutputException e)
        {
            await RecordAsync(provider.Id, null, e.Model ?? "unknown", request.Purpose, e.InputTokens, e.OutputTokens, 0, repair, valid: false, backlog, promptHash, null, ct);
            return (null, [e.Message], e.Output);
        }

        var node = JsonNode.Parse(result.Value.GetRawText());
        var schema = SchemaLibrary.Canonical(request.SchemaName);
        var errors = node is JsonObject ? SchemaLibrary.Validate(request.SchemaName, SchemaTranslator.NormalizeNulls(node, schema)!.ToJsonString()) : ["The answer is not a JSON object."];
        var valid = errors.Count == 0;
        await RecordAsync(result.ProviderKey ?? provider.Id, result.ProviderId, result.Model, request.Purpose, result.InputTokens, result.OutputTokens,
            result.CostUsd, repair, valid, backlog, promptHash, result.SchemaHash, ct);
        return valid
            ? (new LlmAnswer((JsonObject)node!, result.Model, result.ProviderKey ?? provider.Id, result.SchemaHash, false), [], null)
            : (null, errors, result.Value.GetRawText());
    }

    /// <summary>
    /// One answer from a provider batch (ADR 0015): validated like a live answer and recorded as backlog usage at the
    /// batch price. Null when it is missing or invalid; the stage then calls the provider directly, with the usual repair.
    /// </summary>
    public async Task<(LlmAnswer? Answer, string? Error)> AcceptBatchAsync(
        string providerKey, Guid providerId, LlmJsonRequest request, BatchItemResult item, string promptHash, string? schemaHash, CancellationToken ct)
    {
        if (item.Result is not { } result)
        {
            await RecordAsync(providerKey, providerId, item.Model ?? "unknown", request.Purpose, item.InputTokens, item.OutputTokens, 0, false, valid: false,
                backlog: true, promptHash, null, ct);
            return (null, item.Error ?? "No answer.");
        }
        var node = JsonNode.Parse(result.Value.GetRawText());
        var schema = SchemaLibrary.Canonical(request.SchemaName);
        var errors = node is JsonObject ? SchemaLibrary.Validate(request.SchemaName, SchemaTranslator.NormalizeNulls(node, schema)!.ToJsonString()) : ["The answer is not a JSON object."];
        await RecordAsync(providerKey, providerId, result.Model, request.Purpose, result.InputTokens, result.OutputTokens, result.CostUsd, false,
            errors.Count == 0, backlog: true, promptHash, schemaHash, ct);
        return errors.Count == 0
            ? (new LlmAnswer((JsonObject)node!, result.Model, providerKey, schemaHash, false), null)
            : (null, "The answer did not match the expected format.");
    }

    private async Task RecordAsync(string providerKey, Guid? providerId, string model, string purpose, int inTokens, int outTokens, decimal cost,
        bool repair, bool valid, bool backlog, string promptHash, string? schemaHash, CancellationToken ct)
    {
        db.LlmUsage.Add(new LlmUsage
        {
            ProviderId = providerId, ProviderKey = Trim(providerKey, 40), Model = Trim(model, 100), Purpose = purpose,
            InputTokens = inTokens, OutputTokens = outTokens, CostUsd = cost, Repair = repair, Valid = valid, Backlog = backlog,
            PromptHash = promptHash, SchemaHash = schemaHash, At = clock.UtcNow,
        });
        await db.SaveChangesAsync(ct); // counted even if the step fails later
    }

    /// <summary>Live mail always continues; backlog work waits once the month's spend reaches the cap (doc 04 §2).</summary>
    /// <summary>Live mail is allowed up to <see cref="LiveCeiling"/> × the cap, so mail from the public intake address
    /// cannot run up unlimited spend (review L8).</summary>
    public async Task CheckBudgetAsync(bool backlog, CancellationToken ct)
    {
        var json = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        if (OrgSettings.FromJson(json).AiMonthlyBudgetUsd is not { } cap) return;
        var now = clock.UtcNow;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var spent = await db.LlmUsage.AsNoTracking().Where(u => u.At >= monthStart).SumAsync(u => u.CostUsd, ct);
        if (spent >= (backlog ? cap : cap * LiveCeiling)) throw new LlmBudgetExceededException(monthStart.AddMonths(1) - now);
    }

    public const decimal LiveCeiling = 2m;

    public async Task<decimal> SpentThisMonthAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return await db.LlmUsage.AsNoTracking().Where(u => u.At >= monthStart).SumAsync(u => u.CostUsd, ct);
    }

    private static string Cut(string? raw) => raw is null ? "" : raw.Length <= MaxRepairOutputChars ? raw : raw[..MaxRepairOutputChars];
    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>For a pipeline stage: how long to wait for this exception, or null when it is not a waiting kind.</summary>
    public static TimeSpan? WaitFor(Exception e) => e switch
    {
        LlmUnavailableException u => u.RetryAfter ?? TimeSpan.FromMinutes(2),
        LlmProviderConfigException => TimeSpan.FromHours(1), // needs an admin; the work waits rather than failing item by item
        LlmBudgetExceededException b => b.Until < TimeSpan.FromHours(6) ? b.Until : TimeSpan.FromHours(6),
        _ => null,
    };
}
