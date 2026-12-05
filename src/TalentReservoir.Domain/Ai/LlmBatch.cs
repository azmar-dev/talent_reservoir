using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Ai;

public enum LlmBatchItemStatus { Queued, Submitted, Done, Failed }

public enum LlmBatchStatus { Submitted, Done, Failed }

/// <summary>
/// One backlog LLM request waiting for, or sent in, a provider batch (ADR 0015). The request holds text already
/// redacted for the provider (rule 3), as it would be sent live. At most one open item per (kind, entity) (rule 10).
/// A Failed item makes its stage call the provider directly next time, with the usual repair attempt.
/// </summary>
public sealed class LlmBatchItem : IOrgScoped
{
    public const int MaxErrorLength = 300;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public required string Kind { get; set; }
    public Guid EntityId { get; set; }
    public Guid ProviderId { get; set; }
    public Guid? BatchId { get; set; }
    public LlmBatchItemStatus Status { get; set; }

    /// <summary>The <c>LlmJsonRequest</c> as JSON (purpose, schema, prompt version, system prompt, redacted input).</summary>
    public required string RequestJson { get; set; }
    public required string PromptHash { get; set; }

    /// <summary>The validated answer, kept until the stage has applied it.</summary>
    public string? AnswerJson { get; set; }
    public string? Model { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A batch submitted to a provider; polled until it finishes or expires (Gemini: 48 h).</summary>
public sealed class LlmBatch : IOrgScoped
{
    public const int MaxHandleLength = 200;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ProviderId { get; set; }
    public required string Handle { get; set; }
    public LlmBatchStatus Status { get; set; }
    public int ItemCount { get; set; }
    public DateTimeOffset SubmittedAt { get; set; }
    public DateTimeOffset? PolledAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Error { get; set; }
}
