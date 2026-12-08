using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Files;

/// <summary>
/// One per distinct CV file that passed scanning and extraction (doc 02 §Files). The candidate link and the LLM
/// extraction columns arrive in Phases 5 and 6. Candidate data is never auto-deleted (rule 13).
/// </summary>
/// <summary>Skipped: not a CV, so no full AI extraction (ADR 0027).</summary>
public enum ExtractionStatus { Pending, Done, Failed, Skipped }

/// <summary>
/// What a document is (ADR 0027). Only a <see cref="Cv"/> makes or updates a candidate and gets the full AI extraction.
/// Supporting documents (certificates, letters, IDs) and business documents (quotations, company profiles) join the
/// person whose CV came in the same email, or are ignored when the email has no CV.
/// </summary>
public enum DocumentType { Unclassified, Cv, Supporting, Business }

public sealed class CvDocument : IOrgScoped
{
    public const int MaxLanguageLength = 8;
    public const int MaxKindLength = 8;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid? CandidateId { get; set; }
    public required byte[] FileSha256 { get; set; }
    public required byte[] SanitizedPdfSha256 { get; set; }
    public required byte[] TextSha256 { get; set; }
    public required byte[] TextNormalizedSha256 { get; set; }

    /// <summary>What the extractor found inside: pdf, docx, doc, odt, rtf, image or txt.</summary>
    public required string Kind { get; set; }
    public int PageCount { get; set; }
    public int PagesProcessed { get; set; }
    public string? Language { get; set; }
    public bool OcrUsed { get; set; }
    public long Simhash { get; set; }

    /// <summary>The four 16-bit bands of <see cref="Simhash"/>: two hashes within 3 bits share at least one band
    /// exactly (pigeonhole), so near-duplicates are found by indexed band lookups (doc 03 §5.3).</summary>
    public int SimhashBand0 { get; set; }
    public int SimhashBand1 { get; set; }
    public int SimhashBand2 { get; set; }
    public int SimhashBand3 { get; set; }

    /// <summary>Normalized text shorter than this is never used for same-text or near-duplicate matching: empty and
    /// near-empty texts (an image with no readable text) would otherwise all look alike (ADR 0011).</summary>
    public const int MinDedupTextLength = 300;
    public int TextNormalizedLength { get; set; }
    public required string TextContent { get; set; }
    public string[] ExtractWarnings { get; set; } = [];

    /// <summary>LLM extraction (doc 04 §4): stored with model, prompt and schema version (rule 5). Phase 6 validates it.</summary>
    public string? ExtractionJson { get; set; }
    public string? ExtractionModel { get; set; }
    public string? ExtractionPromptVersion { get; set; }
    public string? ExtractionSchemaVersion { get; set; }
    public DateTimeOffset? ExtractedAt { get; set; }

    /// <summary>Pending until the AI extraction ran; Failed when the answer stayed invalid after the repair (doc 04 §4).</summary>
    public ExtractionStatus ExtractionStatus { get; set; } = ExtractionStatus.Pending;
    public string? ExtractionError { get; set; }

    /// <summary>What the document is; Unclassified until the classify stage ran (ADR 0027).</summary>
    public DocumentType DocType { get; set; } = DocumentType.Unclassified;

    /// <summary>Who decided: "rules", or "ai:" and the model name.</summary>
    public string? DocTypeBy { get; set; }
    public const int MaxDocTypeByLength = 120;

    /// <summary>Job-independent profile score 0–100 (doc 04 §5), from this document's extraction.</summary>
    public short? GeneralQualityScore { get; set; }

    public void SetSimhash(long simhash)
    {
        Simhash = simhash;
        var bits = unchecked((ulong)simhash);
        SimhashBand0 = (int)(bits & 0xFFFF);
        SimhashBand1 = (int)((bits >> 16) & 0xFFFF);
        SimhashBand2 = (int)((bits >> 32) & 0xFFFF);
        SimhashBand3 = (int)((bits >> 48) & 0xFFFF);
    }
    public DateTimeOffset CreatedAt { get; set; }
}
