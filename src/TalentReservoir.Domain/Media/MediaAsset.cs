using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Media;

/// <summary>
/// An image an admin uploaded for the organization's branding (ADR 0007). The API only stores the raw
/// bytes in quarantine (CLAUDE.md rule 1); the Worker scans them with ClamAV and has the extractor
/// re-encode them to a clean PNG. Only Ready assets are ever served. At most one asset per purpose is
/// active; older ones are kept (content-addressed, small) so the history stays auditable.
/// </summary>
public sealed class MediaAsset : IOrgScoped
{
    public const int MaxAttempts = 5;
    public const long MaxUploadBytes = 5 * 1024 * 1024;

    public static readonly IReadOnlyDictionary<string, string> AllowedContentTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/webp"] = ".webp",
    };

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public MediaPurpose Purpose { get; set; }

    /// <summary>The company the image belongs to (ADR 0026); null for the group's own images.</summary>
    public Guid? CompanyId { get; set; }
    public MediaStatus Status { get; set; } = MediaStatus.Pending;

    /// <summary>SHA-256 of the uploaded bytes; the quarantine object key is derived from it.</summary>
    public required byte[] SourceSha256 { get; set; }
    public required string SourceContentType { get; set; }
    public long SourceSize { get; set; }

    /// <summary>Key of the clean PNG in the media bucket (content-addressed), once Ready.</summary>
    public string? ResultKey { get; set; }
    public byte[]? ResultSha256 { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }

    public bool Active { get; set; }
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }

    public static string QuarantineKey(Guid orgId, byte[] sha256) => $"{orgId:N}/media/{Convert.ToHexStringLower(sha256)}";
    public static string ResultKeyFor(Guid orgId, byte[] sha256) => $"{orgId:N}/branding/{Convert.ToHexStringLower(sha256)}.png";
}

public enum MediaPurpose
{
    /// <summary>Logo for light backgrounds (header, sign-in page).</summary>
    LogoLight,

    /// <summary>Logo for dark backgrounds (dark mode, brand-coloured header).</summary>
    LogoDark,

    /// <summary>Square icon: browser tab icon and compact header.</summary>
    Icon,
}

public enum MediaStatus
{
    Pending,
    Ready,
    Rejected,
}
