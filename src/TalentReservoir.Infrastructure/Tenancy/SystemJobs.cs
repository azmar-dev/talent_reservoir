namespace TalentReservoir.Infrastructure.Tenancy;

/// <summary>
/// The only types allowed to read across orgs (IgnoreQueryFilters / SystemDbContext), ADR 0002.
/// An architecture test fails the build if IgnoreQueryFilters appears in any other source file.
/// Add entries here only with a review: each one must read routing columns only and hand each item
/// to a tenant-scoped handler.
/// </summary>
public static class SystemJobs
{
    /// <summary>Source file names (without path) allowed to call IgnoreQueryFilters.</summary>
    public static readonly IReadOnlySet<string> AllowList = new HashSet<string>(StringComparer.Ordinal)
    {
        // Filled from Phase 3 on: e.g. "PipelineJobClaimer.cs", "SearchOutboxPoller.cs".
    };
}
