namespace TalentReservoir.Domain.Common;

/// <summary>Entities with created/updated timestamps maintained by the persistence layer.</summary>
public interface IAuditedEntity
{
    DateTimeOffset CreatedAt { get; set; }
    DateTimeOffset? UpdatedAt { get; set; }
}
