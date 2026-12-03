using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Media;

/// <summary>Client for the extractor's POST /images/normalize (raw bytes in, PNG out).</summary>
public sealed class ExtractorImageNormalizer(HttpClient http, TalentReservoirSettings settings) : IImageNormalizer
{
    public const long MaxOutputBytes = 4 * 1024 * 1024;
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public async Task<NormalizedImage> NormalizeAsync(byte[] content, string kind, CancellationToken ct)
    {
        using var body = new ByteArrayContent(content);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var resp = await http.PostAsync(new Uri(settings.ExtractorUrl, $"/images/normalize?kind={Uri.EscapeDataString(kind)}"), body, ct);

        if (resp.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType)
        {
            var problem = await resp.Content.ReadFromJsonAsync<ExtractorError>(ct);
            throw new ImageRejectedException(problem?.Detail ?? "The image could not be read.");
        }
        resp.EnsureSuccessStatusCode();
        if (resp.Content.Headers.ContentType?.MediaType != "image/png" || resp.Content.Headers.ContentLength > MaxOutputBytes)
            throw new InvalidOperationException("Unexpected response from the extractor.");

        // The extractor parses hostile input, so its answer is not trusted either (review L2): bounded read,
        // PNG signature and plausible dimensions. (Magic bytes only; the Worker never decodes the image.)
        var png = await resp.Content.ReadAsByteArrayAsync(ct);
        var (w, h) = (Header(resp, "X-Image-Width"), Header(resp, "X-Image-Height"));
        if (png.Length > MaxOutputBytes || !png.AsSpan().StartsWith(PngSignature) || w is < 1 or > 1200 || h is < 1 or > 1200)
            throw new InvalidOperationException("Unexpected image from the extractor.");
        return new NormalizedImage(png, w, h);
    }

    private static int Header(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var values) && int.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var v)
            ? v
            : throw new InvalidOperationException($"Extractor response lacks {name}.");

    private sealed record ExtractorError(string? Detail);
}
