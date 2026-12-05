using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Social;

public sealed record JobCardRequest(
    [property: JsonPropertyName("lang")] string Lang,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("background")] string? Background,
    [property: JsonPropertyName("accent")] string? Accent,
    [property: JsonPropertyName("logo_png")] string? LogoPng,
    [property: JsonPropertyName("text")] JobCardText Text);

public sealed record JobCardText(
    [property: JsonPropertyName("hiring")] string Hiring,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subtitle")] string Subtitle,
    [property: JsonPropertyName("org_name")] string OrgName,
    [property: JsonPropertyName("code_label")] string CodeLabel,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("apply_label")] string ApplyLabel,
    [property: JsonPropertyName("apply")] string Apply);

/// <summary>
/// Client for the extractor's POST /images/job-card (ADR 0017). The card shows the organization's logo, so it is
/// drawn in the sandbox (rule 1); the Worker only checks the answer's PNG signature and size.
/// </summary>
public sealed class JobCardRenderer(HttpClient http, TalentReservoirSettings settings)
{
    public const long MaxOutputBytes = 4 * 1024 * 1024;
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public async Task<byte[]> RenderAsync(JobCardRequest request, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await http.PostAsJsonAsync(new Uri(settings.ExtractorUrl, "/images/job-card"), request, ct);
        }
        catch (HttpRequestException e)
        {
            throw new ExtractorUnavailableException("The extractor could not be reached.", e);
        }
        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var problem = await resp.Content.ReadFromJsonAsync<ExtractorError>(ct);
                throw new ImageRejectedException(problem?.Detail ?? "The card could not be drawn.");
            }
            if ((int)resp.StatusCode >= 500) throw new ExtractorUnavailableException($"The extractor answered {(int)resp.StatusCode}.");
            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.ContentType?.MediaType != "image/png" || resp.Content.Headers.ContentLength > MaxOutputBytes)
                throw new InvalidOperationException("Unexpected response from the extractor.");
            var png = await resp.Content.ReadAsByteArrayAsync(ct);
            if (png.Length > MaxOutputBytes || !png.AsSpan().StartsWith(PngSignature)
                || Header(resp, "X-Image-Width") != request.Width || Header(resp, "X-Image-Height") != request.Height)
                throw new InvalidOperationException("Unexpected image from the extractor.");
            return png;
        }
    }

    private static int Header(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var values) && int.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : -1;

    private sealed record ExtractorError(string? Detail);
}
