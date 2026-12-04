using Microsoft.EntityFrameworkCore;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.Infrastructure.Scoring;

/// <summary>application.score (entity: application): see <see cref="ApplicationScorer"/>.</summary>
public sealed class ApplicationScoreStage(ApplicationScorer scorer) : IPipelineStage
{
    public string Kind => PipelineKinds.ApplicationScore;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        await scorer.ScoreAsync(entityId, priority == PipelinePriority.Backlog, ct);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// job.rescore (entity: job): after a rubric change, queues application.score for every application of the job
/// that was scored with another version (doc 04 §6). Backlog priority, so live mail stays first.
/// </summary>
public sealed class JobRescoreStage(AppDbContext db, PipelineScheduler scheduler) : IPipelineStage
{
    public string Kind => PipelineKinds.JobRescore;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var version = await db.Jobs.AsNoTracking().Where(j => j.Id == entityId).Select(j => (int?)j.RubricVersion).SingleOrDefaultAsync(ct);
        if (version is null) return StageOutcome.Done;
        var ids = await db.Applications.AsNoTracking()
            .Where(a => a.JobId == entityId && (a.ScoredWithRubricVersion == null || a.ScoredWithRubricVersion != version))
            .Select(a => a.Id).ToListAsync(ct);
        foreach (var id in ids) await scheduler.EnqueueAsync(PipelineKinds.ApplicationScore, id, PipelinePriority.Backlog, ct);
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask;
}
