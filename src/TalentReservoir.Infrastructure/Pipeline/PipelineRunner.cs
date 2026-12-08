using TalentReservoir.Application.Llm;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Pipeline;

/// <summary>Stage concurrency and limits (doc 01 §3, doc 03 §2).</summary>
public sealed record PipelineSettings(int ListWorkers, int FetchWorkers, int ScanWorkers, int ExtractWorkers, int MaxPages)
{
    /// <summary>Extract defaults to 2 (not 4): the extractor container has a 1.5 GB memory limit (ADR 0010).</summary>
    public static readonly PipelineSettings Default = new(2, 4, 4, 2, 50);

    public int WorkersFor(string kind) => kind switch
    {
        PipelineKinds.MessageAttachments => ListWorkers,
        PipelineKinds.AttachmentFetch => FetchWorkers,
        PipelineKinds.AttachmentScan => ScanWorkers,
        PipelineKinds.AttachmentExtract => ExtractWorkers,
        PipelineKinds.AttachmentResolve => 1,   // serialized per org anyway (ADR 0011)
        PipelineKinds.DocumentClassify => 2,
        PipelineKinds.DocumentLlmExtract => 2,  // provider rate limits decide the real pace
        PipelineKinds.CandidateProfile => 1,
        PipelineKinds.ApplicationScore => 2,
        PipelineKinds.JobRescore => 1,
        PipelineKinds.LlmProviderTest => 1,
        PipelineKinds.SearchReindex => 1,
        PipelineKinds.SearchRebuildAll => 1,
        PipelineKinds.ApplicationAttribute => 2, // provider rate limits decide the real pace
        PipelineKinds.SocialConnect => 1,
        PipelineKinds.SocialCheck => 1,
        PipelineKinds.PostWrite => 1,
        PipelineKinds.PostRender => 1,          // the extractor's image slot takes one at a time
        PipelineKinds.PostPublish => 1,
        PipelineKinds.ErasureFiles => 1,
        PipelineKinds.CardPreview => 1,         // quick local drawing; an Admin waits
        PipelineKinds.JobTextDraft => 2,        // a person waits for each; one per person at a time (API)
        _ => 0,
    };
}

/// <summary>What a stage did with its entity.</summary>
public sealed record StageOutcome(bool Completed, string? Error, TimeSpan? Wait = null)
{
    public static readonly StageOutcome Done = new(true, null);

    /// <summary>Not ready yet (e.g. no AI provider configured): run again later without using up an attempt.</summary>
    public static StageOutcome Later(TimeSpan wait, string safeReason) => new(false, safeReason, wait);

    /// <param name="safeError">Shown to admins: no file content, no personal data, no secrets.</param>
    public static StageOutcome Retry(string safeError) => new(false, safeError);
}

/// <summary>One pipeline stage. Runs under the job's tenant; must be safe to run again for the same entity (rule 10).</summary>
public interface IPipelineStage
{
    string Kind { get; }

    Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct);

    /// <summary>Called once when the job failed for good (after <see cref="PipelineJob.MaxAttempts"/> attempts).</summary>
    Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct);
}

/// <summary>
/// Claims jobs of one kind and runs each in its own scope under its own tenant; records Done, a retry with
/// exponential backoff, or Failed after <see cref="PipelineJob.MaxAttempts"/> attempts (doc 01 §3).
/// </summary>
public sealed partial class PipelineRunner(IServiceScopeFactory scopes, IClock clock, ILogger<PipelineRunner> logger)
{
    /// <returns>Whether a job was claimed (false: the queue of this kind is empty right now).</returns>
    public async Task<bool> RunNextAsync(string kind, string workerId, CancellationToken ct)
    {
        PipelineScheduler.Claimed? job;
        await using (var claimScope = scopes.CreateAsyncScope())
        {
            var scheduler = claimScope.ServiceProvider.GetRequiredService<PipelineScheduler>();
            job = (await scheduler.ClaimAsync(kind, 1, workerId, ct)).SingleOrDefault();
        }
        if (job is null) return false;

        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(job.OrgId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stage = scope.ServiceProvider.GetServices<IPipelineStage>().Single(s => s.Kind == job.Kind);
        var priority = await db.PipelineJobs.Where(j => j.Id == job.Id).Select(j => j.Priority).SingleAsync(ct);

        StageOutcome outcome;
        var giveUpNow = false;
        try
        {
            // Claimed again after its attempts ran out: it keeps taking the worker down (lease expiry). Do not run it (review L6).
            outcome = job.Attempts > PipelineJob.MaxAttempts
                ? StageOutcome.Retry("The step stopped the worker repeatedly.")
                : await stage.RunAsync(job.EntityId, priority, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutting down: the lease brings the job back
        }
        catch (Exception e) when (Llm.LlmGateway.WaitFor(e) is { } llmWait)
        {
            outcome = StageOutcome.Later(llmWait, e.Message); // rate limit, outage or budget: the queue waits, nothing is lost (doc 04 §1)
        }
        catch (Exception e)
        {
            outcome = StageOutcome.Retry(SafeMessage(e));
            // Needs an admin (credentials, mailbox, AI key or model): fail now, retry from the UI.
            giveUpNow = e is MailSourceException { Permanent: true } or LlmProviderException;
            if (!IsExpected(e)) Log.Unexpected(logger, e, job.Kind, job.Id);
        }

        db.ChangeTracker.Clear();
        var now = clock.UtcNow;
        var mine = db.PipelineJobs.Where(j => j.Id == job.Id && j.Status == PipelineJobStatus.Running && j.LockedAt == job.LockedAt);
        if (outcome.Completed)
        {
            await mine.ExecuteUpdateAsync(u => u
                .SetProperty(j => j.Status, PipelineJobStatus.Done)
                .SetProperty(j => j.FinishedAt, now)
                .SetProperty(j => j.LockedBy, (string?)null)
                .SetProperty(j => j.LastError, (string?)null), CancellationToken.None);
            return true;
        }

        var error = Truncate(outcome.Error ?? "Failed.");
        if (outcome.Wait is { } wait)
        {
            var later = now + wait;
            await mine.ExecuteUpdateAsync(u => u
                .SetProperty(j => j.Status, PipelineJobStatus.Pending)
                .SetProperty(j => j.RunAfter, later)
                .SetProperty(j => j.Attempts, j => j.Attempts - 1)
                .SetProperty(j => j.LockedBy, (string?)null)
                .SetProperty(j => j.LockedAt, (DateTimeOffset?)null)
                .SetProperty(j => j.LastError, error), CancellationToken.None);
            return true;
        }
        if (job.Attempts >= PipelineJob.MaxAttempts || giveUpNow)
        {
            var updated = await mine.ExecuteUpdateAsync(u => u
                .SetProperty(j => j.Status, PipelineJobStatus.Failed)
                .SetProperty(j => j.FinishedAt, now)
                .SetProperty(j => j.LockedBy, (string?)null)
                .SetProperty(j => j.LastError, error), CancellationToken.None);
            if (updated > 0)
            {
                await stage.GiveUpAsync(job.EntityId, error, CancellationToken.None);
                Log.GaveUp(logger, job.Kind, job.Id, job.EntityId, error);
            }
        }
        else
        {
            var runAfter = now + PipelineJob.RetryDelay(job.Attempts);
            await mine.ExecuteUpdateAsync(u => u
                .SetProperty(j => j.Status, PipelineJobStatus.Pending)
                .SetProperty(j => j.RunAfter, runAfter)
                .SetProperty(j => j.LockedBy, (string?)null)
                .SetProperty(j => j.LockedAt, (DateTimeOffset?)null)
                .SetProperty(j => j.LastError, error), CancellationToken.None);
            Log.Retry(logger, job.Kind, job.Id, job.EntityId, job.Attempts, error);
        }
        return true;
    }

    private static bool IsExpected(Exception e) =>
        e is MailSourceException or VirusScanException or ExtractorUnavailableException or HttpRequestException or LlmProviderException
            or Llm.LlmAnswerRejectedException;

    /// <summary>Messages of the exceptions below are written to be safe (no content, no secrets); others show only their type.</summary>
    private static string SafeMessage(Exception e) => e switch
    {
        MailSourceException or VirusScanException or ExtractorUnavailableException or LlmProviderException or Llm.LlmAnswerRejectedException => e.Message,
        HttpRequestException => "A network request failed.",
        _ => $"Unexpected error ({e.GetType().Name}).",
    };

    private static string Truncate(string s) => s.Length <= PipelineJob.MaxErrorLength ? s : s[..PipelineJob.MaxErrorLength];

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Pipeline {Kind} job {JobId} for {EntityId}: attempt {Attempt} failed ({Error}). Will retry.")]
        public static partial void Retry(ILogger logger, string kind, Guid jobId, Guid entityId, int attempt, string error);

        [LoggerMessage(Level = LogLevel.Error, Message = "Pipeline {Kind} job {JobId} for {EntityId} failed for good ({Error}).")]
        public static partial void GaveUp(ILogger logger, string kind, Guid jobId, Guid entityId, string error);

        [LoggerMessage(Level = LogLevel.Error, Message = "Pipeline {Kind} job {JobId} failed unexpectedly.")]
        public static partial void Unexpected(ILogger logger, Exception e, string kind, Guid jobId);
    }
}
