using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Pipeline;

public enum SearchOp { Upsert, Delete }

/// <summary>A change for the search index (doc 05): written with the data change, consumed by the indexer (Phase 7).</summary>
public sealed class SearchOutboxEntry : IOrgScoped
{
    public long Id { get; set; }
    public Guid OrgId { get; set; }
    public string Entity { get; set; } = "Candidate";
    public Guid EntityId { get; set; }
    public SearchOp Op { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
