using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Search;

/// <summary>A user's named search (doc 05 §7): the request as JSON, private to that user.</summary>
public sealed class SavedSearch : IOrgScoped
{
    public const int MaxNameLength = 100;
    public const int MaxPerUser = 100;
    public const int MaxQueryJsonLength = 8000;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid UserId { get; set; }
    public required string Name { get; set; }
    public required string QueryJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
