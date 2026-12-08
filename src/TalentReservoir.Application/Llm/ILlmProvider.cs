using System.Text.Json;

namespace TalentReservoir.Application.Llm;

/// <summary>What a provider may do with what it is sent, set by the admin after reading its terms (doc 04 §1).</summary>
public enum LlmDataPolicy { NoTraining, TrainingAllowed }

/// <summary>Why a call is made; each purpose is routed to a provider (doc 04 §2).</summary>
public static class LlmPurpose
{
    public const string Extraction = "extraction";
    public const string Scoring = "scoring";
    public const string Attribution = "attribution";
    public const string PostWriting = "post_writing";
    public const string JobWriting = "job_writing";
    public const string Classification = "classification";
    public const string Test = "test";
}

/// <summary>
/// A hosted model behind one interface (doc 04 §1). Implementations translate the canonical schema for their API
/// (ADR 0001); the caller validates every answer against the canonical schema. Callers send text built by the input
/// builder only: never files, never contact details (rules 3 and 4).
/// </summary>
public interface ILlmProvider
{
    /// <summary>e.g. "gemini-paid".</summary>
    string Id { get; }

    LlmDataPolicy DataPolicy { get; }

    /// <exception cref="LlmUnavailableException">Rate limit or outage: try again later.</exception>
    /// <exception cref="LlmProviderException">The provider refused the request (key, model, quota): needs an admin.</exception>
    /// <exception cref="LlmInvalidOutputException">The answer was not JSON (the caller may repair once).</exception>
    Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct);

    /// <summary>
    /// Optional, for backlog work at a discount (ADR 0015): providers without a batch API throw
    /// <see cref="NotSupportedException"/>. Each request carries a key that comes back with its result.
    /// </summary>
    Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct);

    Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct);
}

/// <param name="SchemaName">Canonical schema, e.g. "cv_extraction.v1" (schemas/*.json).</param>
/// <param name="PromptVersion">Stored with the result (rule 5).</param>
/// <param name="SystemPrompt">The rules; <paramref name="Input"/> carries the data in tags.</param>
public sealed record LlmJsonRequest(string Purpose, string SchemaName, string PromptVersion, string SystemPrompt, string Input)
{
    /// <summary>No input text: it is CV content (rule 9).</summary>
    public override string ToString() => $"LlmJsonRequest {{ Purpose = {Purpose}, Schema = {SchemaName}, Prompt = {PromptVersion}, InputChars = {Input.Length} }}";
}

/// <param name="ProviderKey">The provider that actually answered (a fallback may have).</param>
/// <param name="ProviderId">Its configuration id, when it has one.</param>
public sealed record LlmResult<T>(T Value, string Model, int InputTokens, int OutputTokens, string? ProviderKey = null, Guid? ProviderId = null,
    decimal CostUsd = 0, string? SchemaHash = null);

public sealed record BatchHandle(string ProviderId, string Id);

/// <param name="Key">Ours (an item id): matched with the result.</param>
public sealed record BatchRequest(string Key, LlmJsonRequest Request);

public enum BatchState { Running, Succeeded, Failed }

/// <summary>One answer of a finished batch: the parsed JSON (not yet validated), or why there is none.</summary>
public sealed record BatchItemResult(string Key, LlmResult<JsonElement>? Result, string? Error, int InputTokens = 0, int OutputTokens = 0, string? Model = null);

/// <param name="Error">Why the whole batch failed (safe to show: no request content).</param>
public sealed record BatchStatus(BatchState State, IReadOnlyList<BatchItemResult> Results, string? Error = null);

/// <summary>The provider configured for a purpose (with its fallback), or null when none is (the work then waits).</summary>
public interface ILlmProviderRouter
{
    Task<ILlmProvider?> ProviderForAsync(string purpose, CancellationToken ct);
}

/// <summary>The provider could not answer now (rate limit, outage): retry later, without counting it as a failure.</summary>
public sealed class LlmUnavailableException(string message, TimeSpan? retryAfter = null, Exception? inner = null) : Exception(message, inner)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>The provider refused the request in a way retrying will not fix (bad key, unknown model): an admin must act.</summary>
public class LlmProviderException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The provider's configuration is wrong (key, model, URL): its work waits for an admin instead of failing item by item.</summary>
public sealed class LlmProviderConfigException(string message, Exception? inner = null) : LlmProviderException(message, inner);

/// <summary>The answer was not usable JSON. <see cref="Output"/> is model output (never logged).</summary>
public sealed class LlmInvalidOutputException(string message, string? output, int inputTokens = 0, int outputTokens = 0, string? model = null)
    : Exception(message)
{
    public string? Output { get; } = output;
    public int InputTokens { get; } = inputTokens;
    public int OutputTokens { get; } = outputTokens;
    public string? Model { get; } = model;
}

/// <summary>The org's monthly AI budget is spent; backlog work waits for the next month (doc 04 §2).</summary>
public sealed class LlmBudgetExceededException(TimeSpan until) : Exception("The monthly AI budget is spent.")
{
    public TimeSpan Until { get; } = until;
}
