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
}

/// <summary>
/// A hosted model behind one interface (doc 04 §1). Implementations translate the canonical schema for their API and
/// validate every answer against it (ADR 0001). Callers send text built by the input builder only: never files, never
/// contact details (rules 3 and 4).
/// </summary>
public interface ILlmProvider
{
    /// <summary>e.g. "gemini-paid".</summary>
    string Id { get; }

    LlmDataPolicy DataPolicy { get; }

    Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct);

    /// <summary>Optional: providers without a batch API throw <see cref="NotSupportedException"/>.</summary>
    Task<BatchHandle> SubmitBatchAsync(IEnumerable<LlmJsonRequest> requests, CancellationToken ct);

    Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct);
}

/// <param name="SchemaName">Canonical schema, e.g. "cv_extraction.v1" (schemas/*.json).</param>
/// <param name="PromptVersion">Stored with the result (rule 5).</param>
public sealed record LlmJsonRequest(string Purpose, string SchemaName, string PromptVersion, string SystemPrompt, string Input)
{
    /// <summary>No input text: it is CV content (rule 9).</summary>
    public override string ToString() => $"LlmJsonRequest {{ Purpose = {Purpose}, Schema = {SchemaName}, Prompt = {PromptVersion}, InputChars = {Input.Length} }}";
}

public sealed record LlmResult<T>(T Value, string Model, int InputTokens, int OutputTokens);

public sealed record BatchHandle(string ProviderId, string Id);

public sealed record BatchStatus(bool Done, IReadOnlyList<JsonElement> Results);

/// <summary>The provider configured for a purpose, or null when none is (the work then waits).</summary>
public interface ILlmProviderRouter
{
    ILlmProvider? ProviderFor(string purpose);
}

/// <summary>The provider could not answer now (rate limit, outage): retry later.</summary>
public sealed class LlmUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
