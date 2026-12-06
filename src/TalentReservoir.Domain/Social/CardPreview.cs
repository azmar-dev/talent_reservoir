using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Social;

public enum CardPreviewStatus { Pending, Ready, Failed }

/// <summary>
/// A preview of the job post image while an Admin designs it (ADR 0025): the design as it stands in the form, drawn
/// for a sample job. The extractor draws it (the card shows the uploaded logo, rule 1) and the API has no egress
/// (ADR 0003), so the Worker answers and the page polls. Only the person who asked reads it, and each new request
/// replaces their older ones, so the table holds at most a few small images per Admin.
/// </summary>
public sealed class CardPreview : IOrgScoped, IAuditedEntity
{
    public const int MaxImageBytes = 4 * 1024 * 1024;
    public const int MaxErrorLength = 300;

    /// <summary>Previews one person may ask for in an hour. Drawing is local and quick; this only stops a runaway page.</summary>
    public const int HourlyLimit = 300;

    /// <summary>A preview still pending after this is not drawn: the page has stopped waiting.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(1);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RequestedBy { get; set; }

    /// <summary>"en", "ar" or "ckb".</summary>
    public string Language { get; set; } = "en";

    /// <summary>The design to draw, as JSON (the same shape as organizations.settings.socialCard).</summary>
    public string DesignJson { get; set; } = "{}";

    public CardPreviewStatus Status { get; set; } = CardPreviewStatus.Pending;
    public byte[]? Image { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }

    /// <summary>Why it failed, safe to show.</summary>
    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
