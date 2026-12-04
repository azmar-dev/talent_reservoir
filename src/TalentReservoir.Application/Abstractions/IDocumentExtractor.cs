namespace TalentReservoir.Application.Abstractions;

/// <summary>
/// Text and a sanitized PDF from an untrusted CV file, made in the extractor sandbox (doc 03 §4, CLAUDE.md
/// rule 1). Worker only, and only for bytes ClamAV passed as clean.
/// </summary>
public interface IDocumentExtractor
{
    /// <exception cref="ExtractorUnavailableException">Timeout, crash or no answer: retry later.</exception>
    Task<DocumentExtraction> ExtractAsync(byte[] content, int maxPages, CancellationToken ct);
}

/// <summary>Either <see cref="Rejected"/> (with a stable reason code) or the extracted text and sanitized PDF.</summary>
public sealed record DocumentExtraction(
    string? RejectReason,
    string? RejectMessage,
    string Kind,
    string Text,
    string TextNormalized,
    int Pages,
    int PagesProcessed,
    string? Language,
    bool OcrUsed,
    IReadOnlyList<string> Warnings,
    byte[] SanitizedPdf)
{
    public bool Rejected => RejectReason is not null;

    public static DocumentExtraction Refused(string reason, string message) =>
        new(reason, message, "", "", "", 0, 0, null, false, [], []);

    /// <summary>No text, no file content (rule 9).</summary>
    public override string ToString() => $"DocumentExtraction {{ Kind = {Kind}, Pages = {Pages}, Rejected = {RejectReason} }}";
}

public sealed class ExtractorUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
