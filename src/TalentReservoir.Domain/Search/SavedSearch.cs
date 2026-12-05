using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Search;

/// <summary>
/// A user's named search (doc 05 §7): the request as JSON, private to that user. With <see cref="AlertEnabled"/> the
/// owner gets a daily email digest of how many candidates were received since the last one (counts and links, no
/// names), and the search shows a "new" count in the app until it is opened (ADR 0020).
/// </summary>
public sealed class SavedSearch : IOrgScoped
{
    public const int MaxNameLength = 100;
    public const int MaxPerUser = 100;
    public const int MaxQueryJsonLength = 8000;
    public const int MaxAlertsPerUser = 20;

    /// <summary>The digest goes out from this local time (the user's time zone, else the org's).</summary>
    public static readonly TimeOnly DigestFrom = new(7, 0);

    /// <summary>The search index trails Postgres by seconds: the digest watermark stays this far behind, so a CV
    /// received just before a digest is counted (perhaps twice) rather than lost.</summary>
    public static readonly TimeSpan IndexLagAllowance = TimeSpan.FromMinutes(1);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid UserId { get; set; }
    public required string Name { get; set; }
    public required string QueryJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public bool AlertEnabled { get; set; }

    /// <summary>The next digest counts candidates received (last seen) at or after this.</summary>
    public DateTimeOffset? AlertSince { get; set; }

    /// <summary>The owner's local date of the last digest pass for this search (one a day).</summary>
    public DateOnly? AlertSentOn { get; set; }

    /// <summary>When the owner last opened the search: the in-app "new" count starts here.</summary>
    public DateTimeOffset? SeenAt { get; set; }

    /// <summary>Starts (or restarts, after the query changed) counting from now.</summary>
    public void ResetAlert(DateTimeOffset now)
    {
        AlertSince = now;
        SeenAt = now;
    }
}
