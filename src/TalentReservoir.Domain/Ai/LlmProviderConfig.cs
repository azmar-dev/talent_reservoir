using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Ai;

public enum LlmProviderKind { Gemini, OpenAiCompatible }

/// <summary>What a provider may do with what it is sent (doc 04 §1). Set by the admin after reading the provider's terms.</summary>
public enum LlmProviderDataPolicy { NoTraining, TrainingAllowed }

public enum LlmProviderTestStatus { Never, Requested, Succeeded, Failed }

/// <summary>
/// An LLM endpoint configured in Admin → AI (doc 02 llm_providers). The API key is encrypted with Data Protection
/// (rule 7) and only ever decrypted in the Worker, which is the only service with egress (ADR 0003).
/// </summary>
public sealed class LlmProviderConfig : IOrgScoped
{
    public const int MaxKeyLength = 40;
    public const int MaxModelLength = 100;
    public const int MaxUrlLength = 300;
    public const int MaxMessageLength = 500;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }

    /// <summary>Short unique name, e.g. "gemini-paid".</summary>
    public required string Key { get; set; }
    public LlmProviderKind Kind { get; set; }
    public required string BaseUrl { get; set; }
    public required string Model { get; set; }
    public byte[]? ApiKeyEncrypted { get; set; }
    public LlmProviderDataPolicy DataPolicy { get; set; } = LlmProviderDataPolicy.TrainingAllowed;

    /// <summary>Requests and tokens per minute (0 = no limit).</summary>
    public int Rpm { get; set; }
    public int Tpm { get; set; }

    /// <summary>USD per million tokens, for llm_usage costs and the budget cap.</summary>
    public decimal CostInPer1M { get; set; }
    public decimal CostOutPer1M { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>Schema keyword support of this endpoint (ADR 0001): unsupported keywords are left out of the request
    /// and enforced only by validation against the canonical schema.</summary>
    public bool SupportsPattern { get; set; }
    public bool SupportsLengthLimits { get; set; } = true;

    /// <summary>
    /// Backlog AI work goes through the provider's Batch API (Gemini only: half price, results within 24 h; doc 04 §2,
    /// ADR 0015). Off by default; live mail never waits for a batch.
    /// </summary>
    public bool UseBatchForBacklog { get; set; }

    /// <summary>Extra request settings (JSON object), added to every live request; see <see cref="ExtraRequestSettings"/>.</summary>
    public string? ExtraRequestJson { get; set; }

    public LlmProviderTestStatus TestStatus { get; set; } = LlmProviderTestStatus.Never;
    public string? TestMessage { get; set; }
    public DateTimeOffset? TestedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Which provider serves a purpose, with an optional fallback (doc 02 llm_routes).</summary>
public sealed class LlmRoute : IOrgScoped
{
    public Guid OrgId { get; set; }
    public required string Purpose { get; set; }
    public Guid ProviderId { get; set; }
    public Guid? FallbackProviderId { get; set; }
}

/// <summary>One provider call: tokens and computed cost (doc 04 §2). No prompt or answer text is stored here.</summary>
public sealed class LlmUsage : IOrgScoped
{
    public long Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid? ProviderId { get; set; }
    public required string ProviderKey { get; set; }
    public required string Model { get; set; }
    public required string Purpose { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public decimal CostUsd { get; set; }

    /// <summary>The second call after an invalid answer (ADR 0001 measures how often translation costs a repair).</summary>
    public bool Repair { get; set; }

    /// <summary>Answer parsed and matched the canonical schema.</summary>
    public bool Valid { get; set; }
    public bool Backlog { get; set; }
    public string? PromptHash { get; set; }
    public string? SchemaHash { get; set; }
    public DateTimeOffset At { get; set; }

    public static decimal Cost(int inputTokens, int outputTokens, decimal inPer1M, decimal outPer1M) =>
        decimal.Round((inputTokens * inPer1M + outputTokens * outPer1M) / 1_000_000m, 5);
}

public static class LlmPurposes
{
    public const string Extraction = "extraction";
    public const string Scoring = "scoring";
    public const string Attribution = "attribution";
    public const string PostWriting = "post_writing";

    /// <summary>"Write with AI" on the job form. Without its own route, the post writing route serves it.</summary>
    public const string JobWriting = "job_writing";

    /// <summary>"Is this a CV?" for each attachment (ADR 0027). Without its own route, the extraction route serves it.</summary>
    public const string Classification = "classification";

    public static readonly IReadOnlyList<string> All = [Extraction, Classification, Scoring, Attribution, PostWriting, JobWriting];
}
