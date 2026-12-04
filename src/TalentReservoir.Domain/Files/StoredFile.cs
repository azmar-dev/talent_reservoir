using System.Globalization;
using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Files;

public enum StorageTier { Quarantine, Clean, Archive, Purged }

public enum AvStatus { Pending, Clean, Infected, Error }

/// <summary>
/// A content-addressed blob, per org (doc 02 §Files). Orgs never share bytes, so erasing in one org can never
/// delete another org's file. Originals live in cv-quarantine; sanitized PDFs (made by the extractor) in cv-clean.
/// </summary>
public sealed class StoredFile : IOrgScoped
{
    public const long MaxBytes = 25 * 1024 * 1024; // doc 03 §2
    public const int MaxSignatureLength = 200;

    public Guid OrgId { get; set; }
    public required byte[] Sha256 { get; set; }
    public long SizeBytes { get; set; }

    /// <summary>The outer type from the leading bytes (<see cref="FileSignature"/>), never from a name or declared MIME.</summary>
    public string? MimeDetected { get; set; }
    public string? OriginalExt { get; set; }
    public StorageTier Tier { get; set; } = StorageTier.Quarantine;
    public string? ObjectKey { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public long? CompressedSizeBytes { get; set; }
    public DateTimeOffset? PurgedAt { get; set; }
    public AvStatus AvStatus { get; set; } = AvStatus.Pending;
    public string? AvSignature { get; set; }
    public DateTimeOffset? AvScannedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary><c>org/&lt;org_id&gt;/sha256/&lt;aa&gt;/&lt;sha256&gt;</c> (doc 03 §3), the same in every bucket.</summary>
    public static string KeyFor(Guid orgId, ReadOnlySpan<byte> sha256)
    {
        var hex = Convert.ToHexStringLower(sha256);
        return string.Create(CultureInfo.InvariantCulture, $"org/{orgId:D}/sha256/{hex[..2]}/{hex}");
    }

    /// <summary>A short, safe extension from a file name (for display and downloads only; never used to decide the type).</summary>
    public static string? ExtensionOf(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var dot = fileName.LastIndexOf('.');
        if (dot < 0 || dot == fileName.Length - 1) return null;
        var ext = fileName[(dot + 1)..].ToLowerInvariant();
        return ext.Length <= 10 && ext.All(char.IsAsciiLetterOrDigit) ? ext : null;
    }
}
