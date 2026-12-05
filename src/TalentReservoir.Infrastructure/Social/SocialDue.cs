using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Social;

/// <summary>
/// Named system job (rule 14): the orgs with scheduled posts that are due, or connected channels whose daily check
/// is due. Reads org ids only; each org is then handled under its own tenant by <see cref="SocialSweep"/>.
/// </summary>
public sealed class SocialDue(AppDbContext db, IClock clock)
{
    public async Task<List<Guid>> OrgsAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var checkBefore = now - SocialSweep.CheckEvery;
        var posts = await db.JobPosts.IgnoreQueryFilters().Where(p => p.Status == JobPostStatus.Scheduled && p.ScheduledAt <= now)
            .Select(p => p.OrgId).Distinct().ToListAsync(ct);
        var accounts = await db.SocialAccounts.IgnoreQueryFilters()
            .Where(a => a.ConnectState == SocialConnectState.Connected && (a.LastCheckAt == null || a.LastCheckAt < checkBefore))
            .Select(a => a.OrgId).Distinct().ToListAsync(ct);
        return [.. posts.Union(accounts)];
    }
}
