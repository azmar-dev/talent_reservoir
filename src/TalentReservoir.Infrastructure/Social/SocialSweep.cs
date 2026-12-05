using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.Infrastructure.Social;

/// <summary>For one org (tenant set): queue due scheduled posts and the daily channel checks.</summary>
public sealed class SocialSweep(AppDbContext db, PipelineScheduler scheduler, IClock clock)
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(24);

    public async Task RunAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var due = await db.JobPosts.Where(p => p.Status == JobPostStatus.Scheduled && p.ScheduledAt <= now).Select(p => p.Id).Take(100).ToListAsync(ct);
        foreach (var id in due)
        {
            // Scheduled → Publishing exactly once, even with two Workers.
            var moved = await db.JobPosts.Where(p => p.Id == id && p.Status == JobPostStatus.Scheduled)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, JobPostStatus.Publishing).SetProperty(p => p.SendStartedAt, (DateTimeOffset?)null), ct);
            if (moved == 1) await scheduler.EnqueueAsync(PipelineKinds.PostPublish, id, PipelinePriority.Live, ct);
        }
        var checkBefore = now - CheckEvery;
        var accounts = await db.SocialAccounts.Where(a => a.ConnectState == SocialConnectState.Connected && (a.LastCheckAt == null || a.LastCheckAt < checkBefore))
            .Select(a => a.Id).ToListAsync(ct);
        foreach (var id in accounts) await scheduler.EnqueueAsync(PipelineKinds.SocialCheck, id, PipelinePriority.Live, ct);
    }
}
