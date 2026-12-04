namespace TalentReservoir.Domain.Mail;

/// <summary>Which attachments of a message go to the threat pipeline (doc 03 §1.1).</summary>
public static class AttachmentSelection
{
    private static readonly string[] ImageTypes = ["image/jpeg", "image/png", "image/tiff", "image/heic", "image/heif", "image/webp"];

    /// <summary>
    /// All non-inline attachments. Inline images (signatures, logos) are skipped, unless there is nothing else and
    /// they are a supported image type (a CV photographed and pasted into the body).
    /// </summary>
    public static IReadOnlyList<T> Select<T>(IReadOnlyList<T> attachments, Func<T, bool> isInline, Func<T, string?> contentType)
    {
        var files = attachments.Where(a => !isInline(a)).ToList();
        if (files.Count > 0) return files;
        return attachments.Where(a => contentType(a) is { } t && ImageTypes.Contains(t.Split(';')[0].Trim(), StringComparer.OrdinalIgnoreCase)).ToList();
    }
}
