namespace TalentReservoir.Application.Abstractions;

/// <summary>
/// Re-encodes an uploaded image to a clean PNG in the extractor sandbox (the only place untrusted files
/// are opened, CLAUDE.md rule 1). Worker only.
/// </summary>
public interface IImageNormalizer
{
    /// <param name="kind">"logo" (wide, bounded box) or "icon" (square).</param>
    /// <exception cref="ImageRejectedException">The extractor refused the file (not an image, too large, ...).</exception>
    Task<NormalizedImage> NormalizeAsync(byte[] content, string kind, CancellationToken ct);
}

public sealed record NormalizedImage(byte[] Png, int Width, int Height);

/// <summary>A definite refusal: retrying will not help. Its message is safe to show to an admin.</summary>
public sealed class ImageRejectedException(string message) : Exception(message);
