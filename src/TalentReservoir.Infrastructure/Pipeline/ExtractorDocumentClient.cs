using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Files;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Pipeline;

/// <summary>
/// Client for the extractor's POST /extract: raw bytes in, JSON with text and the sanitized PDF out (ADR 0010).
/// The extractor parses hostile input, so its answer is not trusted either: bounded size, known reason codes,
/// a PDF signature, sane numbers.
/// </summary>
public sealed class ExtractorDocumentClient(HttpClient http, TalentReservoirSettings settings) : IDocumentExtractor
{
    public const long MaxResponseBytes = 128L * 1024 * 1024;
    public const int MaxTextChars = 1_000_000;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120); // extractor's own limit is 60 s per file, plus queueing

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<DocumentExtraction> ExtractAsync(byte[] content, int maxPages, CancellationToken ct)
    {
        using var body = new ByteArrayContent(content);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        HttpResponseMessage resp;
        try
        {
            resp = await http.PostAsync(new Uri(settings.ExtractorUrl, string.Create(CultureInfo.InvariantCulture, $"/extract?max_pages={maxPages}")), body, ct);
        }
        catch (HttpRequestException e)
        {
            throw new ExtractorUnavailableException("The extractor could not be reached.", e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new ExtractorUnavailableException("The extractor did not answer in time.", e);
        }

        using (resp)
        {
            if (resp.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.TooManyRequests)
                throw new ExtractorUnavailableException("The extractor could not process the file right now.");
            if (resp.StatusCode != HttpStatusCode.OK || resp.Content.Headers.ContentType?.MediaType != "application/json"
                || resp.Content.Headers.ContentLength > MaxResponseBytes)
                throw new ExtractorUnavailableException($"Unexpected response from the extractor ({(int)resp.StatusCode}).");

            Answer? answer;
            try
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                answer = await JsonSerializer.DeserializeAsync<Answer>(stream, Json, ct);
            }
            catch (JsonException e)
            {
                throw new ExtractorUnavailableException("The extractor's answer could not be read.", e);
            }
            return Validate(answer);
        }
    }

    private static DocumentExtraction Validate(Answer? a)
    {
        if (a is null) throw new ExtractorUnavailableException("The extractor's answer was empty.");
        if (a.Status == "rejected")
        {
            var reason = a.Reason is { } r && RejectReasons.All.Contains(r) ? r : RejectReasons.Corrupt;
            var message = Attachment.Truncate(a.Message, Attachment.MaxErrorLength) ?? "The file was refused.";
            return DocumentExtraction.Refused(reason, message);
        }
        if (a.Status != "ok" || a.PdfBase64 is null || a.Text is null || a.TextNormalized is null
            || a.PagesProcessed is < 0 or > 500 || a.Kind is null || !Kinds.Contains(a.Kind))
            throw new ExtractorUnavailableException("The extractor's answer was incomplete.");

        byte[] pdf;
        try
        {
            pdf = Convert.FromBase64String(a.PdfBase64);
        }
        catch (FormatException e)
        {
            throw new ExtractorUnavailableException("The extractor's PDF could not be read.", e);
        }
        if (!pdf.AsSpan().StartsWith("%PDF-"u8)) throw new ExtractorUnavailableException("The extractor did not return a PDF.");

        var language = a.Language is { Length: > 0 and <= CvDocument.MaxLanguageLength } l && l.All(char.IsAsciiLetterLower) ? l : null;
        var warnings = (a.Warnings ?? []).Take(20).Select(w => Attachment.Truncate(w, 200)!).ToList();
        // A file may claim any page count: clamp it rather than failing (and retrying) forever (review L3).
        return new DocumentExtraction(null, null, a.Kind, Cap(a.Text), Cap(a.TextNormalized), Math.Clamp(a.Pages, 0, 100_000), a.PagesProcessed,
            language == "und" ? null : language, a.OcrUsed, warnings, pdf);
    }

    private static string Cap(string s) => s.Length <= MaxTextChars ? s : s[..MaxTextChars];

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "pdf", "docx", "doc", "odt", "rtf", "image", "txt" };

    private sealed record Answer(
        string? Status, string? Reason, string? Message, string? Kind, string? Text,
        [property: JsonPropertyName("text_normalized")] string? TextNormalized,
        int Pages,
        [property: JsonPropertyName("pages_processed")] int PagesProcessed,
        string? Language,
        [property: JsonPropertyName("ocr_used")] bool OcrUsed,
        List<string>? Warnings,
        [property: JsonPropertyName("pdf_base64")] string? PdfBase64);
}
