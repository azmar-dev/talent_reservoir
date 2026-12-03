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

        var png = await resp.Content.ReadAsByteArrayAsync(ct);
        return new NormalizedImage(png, Header(resp, "X-Image-Width"), Header(resp, "X-Image-Height"));
    }

    private static int Header(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var values) && int.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var v)
            ? v
            : throw new InvalidOperationException($"Extractor response lacks {name}.");

    private sealed record ExtractorError(string? Detail);
}
