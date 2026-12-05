using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Backlog;

public enum BacklogImportStatus { NotStarted, Running, Paused }

/// <summary>
/// An org's backlog import (doc 03 §7, ADR 0015). Historical mail is listed and stored as sources sync, but its
/// pipeline (download, scan, extract, AI) waits until an admin has seen the estimate and started the import. Pausing
/// stops new backlog work; live mail is never held. One row per org, created when first started.
/// </summary>
public sealed class BacklogImport : IOrgScoped
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public BacklogImportStatus Status { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public Guid? StartedBy { get; set; }

    /// <summary>When it last started or resumed, and how many emails were done then: the rate for the ETA.</summary>
    public DateTimeOffset? ResumedAt { get; set; }
    public int ProcessedAtResume { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>What the backlog will cost and take, shown before it starts (doc 10 Phase 9). Rough, and labelled so.</summary>
public static class BacklogEstimate
{
    /// <summary>Typical CV extraction call when this org has no history yet (doc 04 §4: about 3–4k tokens in, 1k out).</summary>
    public const int DefaultExtractionInputTokens = 3_500;
    public const int DefaultExtractionOutputTokens = 1_200;
    public const int AttributionInputTokens = 900;
    public const int AttributionOutputTokens = 80;

    /// <summary>Download, scan and extract per CV with the default workers, measured on the reference VM (ADR 0010).</summary>
    public static readonly TimeSpan DefaultSecondsPerCv = TimeSpan.FromSeconds(4);

    /// <summary>Gemini Batch mode costs half the standard price (doc 04 §2).</summary>
    public const decimal BatchDiscount = 0.5m;

    public static decimal Cost(int calls, int inTokens, int outTokens, decimal inPer1M, decimal outPer1M, bool batch) =>
        decimal.Round(calls * (inTokens * inPer1M + outTokens * outPer1M) / 1_000_000m * (batch ? BatchDiscount : 1m), 2, MidpointRounding.AwayFromZero);

    /// <summary>The slower of local processing and the provider's request-per-minute limit.</summary>
    public static TimeSpan Duration(int cvs, TimeSpan perCv, int? rpm)
    {
        var local = perCv * cvs;
        var remote = rpm is > 0 ? TimeSpan.FromMinutes((double)cvs / rpm.Value) : TimeSpan.Zero;
        return local > remote ? local : remote;
    }
}
