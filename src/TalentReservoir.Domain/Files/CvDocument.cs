using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Files;

/// <summary>
/// One per distinct CV file that passed scanning and extraction (doc 02 §Files). The candidate link and the LLM
/// extraction columns arrive in Phases 5 and 6. Candidate data is never auto-deleted (rule 13).
/// </summary>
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
    public required string TextContent { get; set; }
    public string[] ExtractWarnings { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}
