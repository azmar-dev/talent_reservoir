using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Organizations;

/// <summary>A tenant. Branding and other settings live in <see cref="SettingsJson"/> (typed in Phase 1).</summary>
public sealed class Organization : IAuditedEntity
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string Slug { get; set; }
    public string SettingsJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>The org-local date the nightly file lifecycle pass last finished (doc 03 §8). Operational state only.</summary>
    public DateOnly? FileLifecycleRunOn { get; set; }

    /// <summary>Counts from the last finished pass (JSON), shown in Admin → Storage.</summary>
    public string? FileLifecycleLastRunJson { get; set; }
}
