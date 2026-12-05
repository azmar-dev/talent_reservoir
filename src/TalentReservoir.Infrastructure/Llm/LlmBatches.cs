using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>What a stage saved with a batched request: the request as it would be sent live, the data policy it was
/// redacted for, and whatever the stage needs to apply the answer (e.g. attribution's job refs).</summary>
public sealed record BatchedRequest(LlmJsonRequest Request, LlmDataPolicy Policy, JsonNode? Context = null);

/// <summary><see cref="Direct"/>: the batch lost this request; call the provider directly this time.</summary>
public enum BatchStep { NotBatched, Waiting, Answered, Direct }

/// <summary>Where a stage's batched request stands; <see cref="ItemId"/> is consumed once the answer is applied.</summary>
public sealed record BatchCheck(BatchStep Step, LlmAnswer? Answer = null, BatchedRequest? Saved = null, Guid? ItemId = null);

/// <summary>
/// The stage side of batch mode (ADR 0015). Backlog work for a provider with <c>UseBatchForBacklog</c> is queued here
/// instead of being sent; the stage waits and is woken when the answer is in. A failed item is removed and the stage
/// calls the provider directly, with the usual repair (doc 04 §4). Live work never goes through a batch.
/// </summary>
public sealed class LlmBatching(AppDbContext db, IIdGenerator ids, IClock clock)
{
    public static readonly TimeSpan Wait = TimeSpan.FromHours(1);
    public const string WaitReason = "Waiting for the AI batch.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The provider routed for the purpose, when it takes backlog work in batches (Gemini only).</summary>
    public Task<LlmProviderConfig?> BatchProviderAsync(string purpose, CancellationToken ct) =>
        db.LlmRoutes.AsNoTracking().Where(r => r.Purpose == purpose)
            .Join(db.LlmProviders.AsNoTracking(), r => r.ProviderId, p => p.Id, (r, p) => p)
            .Where(p => p.Enabled && p.UseBatchForBacklog && p.Kind == LlmProviderKind.Gemini && p.ApiKeyEncrypted != null)
            .SingleOrDefaultAsync(ct);

    /// <summary>Removes a failed item (so the caller calls directly) and reports a waiting or answered one.</summary>
    public async Task<BatchCheck> CheckAsync(string kind, Guid entityId, CancellationToken ct)
    {
        var item = await db.LlmBatchItems.AsNoTracking().Where(i => i.Kind == kind && i.EntityId == entityId)
            .OrderByDescending(i => i.CreatedAt).FirstOrDefaultAsync(ct);
        switch (item?.Status)
        {
            case null:
                return new BatchCheck(BatchStep.NotBatched);
            case LlmBatchItemStatus.Queued or LlmBatchItemStatus.Submitted:
                return new BatchCheck(BatchStep.Waiting);
            case LlmBatchItemStatus.Failed:
                await db.LlmBatchItems.Where(i => i.Kind == kind && i.EntityId == entityId && i.Status == LlmBatchItemStatus.Failed).ExecuteDeleteAsync(ct);
                return new BatchCheck(BatchStep.Direct);
            default:
                var saved = Read(item.RequestJson);
                var answer = JsonNode.Parse(item.AnswerJson ?? "null") as JsonObject;
                if (saved is null || answer is null)
                {
                    await ConsumeAsync(item.Id, ct);
                    return new BatchCheck(BatchStep.Direct);
                }
                return new BatchCheck(BatchStep.Answered, new LlmAnswer(answer, item.Model ?? "unknown", "batch", null, false), saved, item.Id);
        }
    }

    /// <summary>Queues a request (a no-op when one is already open for the entity, rule 10).</summary>
    public Task QueueAsync(string kind, Guid entityId, Guid providerId, BatchedRequest request, string promptHash, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var json = JsonSerializer.Serialize(request, Json);
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO llm_batch_items (id, org_id, kind, entity_id, provider_id, status, request, prompt_hash, created_at, updated_at)
            SELECT {ids.NewId()}, p.org_id, {kind}, {entityId}, p.id, 'Queued', CAST({json} AS jsonb), {promptHash}, {now}, {now}
            FROM llm_providers p WHERE p.id = {providerId} AND p.org_id = {db.CurrentOrgId}
            ON CONFLICT (kind, entity_id) WHERE status IN ('Queued', 'Submitted') DO NOTHING
            """, ct);
    }

    /// <summary>The answer was applied: the item has done its job.</summary>
    public Task ConsumeAsync(Guid itemId, CancellationToken ct) => db.LlmBatchItems.Where(i => i.Id == itemId).ExecuteDeleteAsync(ct);

    public static BatchedRequest? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<BatchedRequest>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// The provider side of batch mode, for the current org (ADR 0015): submits queued items once enough have gathered
/// (or the oldest has waited long enough), polls submitted batches, validates every answer through the gateway
/// (recorded at the batch price), and wakes the waiting pipeline jobs. Any failure leaves the item Failed, and its
/// stage then calls the provider directly.
/// </summary>
public sealed partial class LlmBatchProcessor(
    AppDbContext db, ILlmProviderFactory factory, LlmGateway gateway, IIdGenerator ids, IClock clock, ILogger<LlmBatchProcessor> logger)
{
    public const int MinItems = 100;
    public const int MaxItems = 1_000;
    public static readonly TimeSpan MaxQueueWait = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(5);

    /// <summary>Gemini keeps a batch for 48 h; after that we stop waiting.</summary>
    public static readonly TimeSpan Expiry = TimeSpan.FromHours(50);

    /// <summary>Applied answers are deleted by their stage; what no stage will read again goes after this long (review L1).</summary>
    public static readonly TimeSpan KeepFinished = TimeSpan.FromDays(7);

    public async Task RunAsync(CancellationToken ct)
    {
        await SubmitAsync(ct);
        await PollAsync(ct);
        var old = clock.UtcNow - KeepFinished;
        await db.LlmBatchItems.Where(i => (i.Status == LlmBatchItemStatus.Done || i.Status == LlmBatchItemStatus.Failed) && i.UpdatedAt < old).ExecuteDeleteAsync(ct);
    }

    public async Task SubmitAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var groups = await db.LlmBatchItems.AsNoTracking().Where(i => i.Status == LlmBatchItemStatus.Queued)
            .GroupBy(i => i.ProviderId).Select(g => new { ProviderId = g.Key, Count = g.Count(), Oldest = g.Min(i => i.CreatedAt) }).ToListAsync(ct);
        foreach (var group in groups)
        {
            var config = await db.LlmProviders.AsNoTracking().SingleAsync(p => p.Id == group.ProviderId, ct);
            if (!config.Enabled || !config.UseBatchForBacklog || config.Kind != LlmProviderKind.Gemini)
            {
                var stale = await db.LlmBatchItems.Where(i => i.ProviderId == config.Id && i.Status == LlmBatchItemStatus.Queued).ToListAsync(ct);
                await FailAsync(stale, "Batch mode was turned off for this provider.", ct);
                continue;
            }
            if (group.Count < MinItems && now - group.Oldest < MaxQueueWait) continue;
            await SubmitGroupAsync(config, ct);
        }
    }

    private async Task SubmitGroupAsync(LlmProviderConfig config, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // One submitter per org at a time, so no item is ever sent (and paid for) twice.
        if (!await LockAsync(ct)) return;
        var queued = await db.LlmBatchItems.Where(i => i.ProviderId == config.Id && i.Status == LlmBatchItemStatus.Queued)
            .OrderBy(i => i.CreatedAt).Take(MaxItems).ToListAsync(ct);
        var requests = new List<BatchRequest>();
        var items = new List<LlmBatchItem>();
        var unreadable = new List<LlmBatchItem>();
        long size = 0;
        foreach (var item in queued)
        {
            // Redacted for a stricter policy than the provider has now? Then it must be redacted again: direct call (review M1).
            if (LlmBatching.Read(item.RequestJson) is not { } saved || (saved.Policy == LlmDataPolicy.NoTraining && config.DataPolicy != LlmProviderDataPolicy.NoTraining))
            {
                unreadable.Add(item);
                continue;
            }
            size += saved.Request.SystemPrompt.Length + saved.Request.Input.Length + 4_000; // + schema and envelope
            if (size > GeminiProvider.MaxBatchRequestChars * 4L / 5 && items.Count > 0) break;
            requests.Add(new BatchRequest(item.Id.ToString(), saved.Request));
            items.Add(item);
        }
        await FailAsync(unreadable, "The saved request no longer fits this provider; it is sent directly.", ct);
        if (items.Count == 0)
        {
            await tx.CommitAsync(ct);
            return;
        }

        BatchHandle handle;
        try
        {
            handle = await factory.Create(config).SubmitBatchAsync(requests, ct);
        }
        catch (Exception e) when (e is LlmUnavailableException or LlmProviderException or ArgumentException or NotSupportedException or LlmInvalidOutputException)
        {
            await FailAsync(items, Short(e.Message), ct);
            await tx.CommitAsync(ct);
            // Also on a timeout: the provider may have taken the batch, so resubmitting could pay twice (review M6).
            Log.SubmitFailed(logger, config.Id, items.Count);
            return;
        }
        var now = clock.UtcNow;
        var batch = new LlmBatch
        {
            Id = ids.NewId(), ProviderId = config.Id, Handle = handle.Id, Status = LlmBatchStatus.Submitted, ItemCount = items.Count, SubmittedAt = now,
        };
        db.LlmBatches.Add(batch);
        foreach (var item in items)
        {
            item.Status = LlmBatchItemStatus.Submitted;
            item.BatchId = batch.Id;
            item.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        Log.Submitted(logger, batch.Id, config.Id, items.Count);
    }

    private Task<bool> LockAsync(CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(15015, hashtext({db.CurrentOrgId.ToString()})) AS \"Value\"").SingleAsync(ct);

    public async Task PollAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var due = now - PollEvery;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockAsync(ct)) return; // one poller per org: answers are recorded (and paid) once (review L4)
        var batches = await db.LlmBatches.Where(b => b.Status == LlmBatchStatus.Submitted && (b.PolledAt == null || b.PolledAt <= due))
            .OrderBy(b => b.PolledAt != null).ThenBy(b => b.PolledAt).Take(5).ToListAsync(ct);
        foreach (var batch in batches) await PollOneAsync(batch, ct);
        await tx.CommitAsync(ct);
    }

    private async Task PollOneAsync(LlmBatch batch, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var items = await db.LlmBatchItems.Where(i => i.BatchId == batch.Id && i.Status == LlmBatchItemStatus.Submitted).ToListAsync(ct);
        if (now - batch.SubmittedAt > Expiry)
        {
            await FinishAsync(batch, LlmBatchStatus.Failed, "The batch did not finish in time.", items, ct);
            return;
        }
        var config = await db.LlmProviders.AsNoTracking().SingleAsync(p => p.Id == batch.ProviderId, ct);
        BatchStatus status;
        try
        {
            status = await factory.Create(config).PollBatchAsync(new BatchHandle(config.Key, batch.Handle), ct);
        }
        catch (LlmUnavailableException)
        {
            batch.PolledAt = now;
            await db.SaveChangesAsync(ct);
            return;
        }
        catch (Exception e) when (e is LlmProviderException or LlmInvalidOutputException or JsonException or ArgumentException)
        {
            await FinishAsync(batch, LlmBatchStatus.Failed, Short(e is JsonException ? "The batch status could not be read." : e.Message), items, ct);
            return;
        }
        if (status.State == BatchState.Running)
        {
            batch.PolledAt = now;
            await db.SaveChangesAsync(ct);
            return;
        }
        if (status.State == BatchState.Failed)
        {
            await FinishAsync(batch, LlmBatchStatus.Failed, Short(status.Error ?? "The batch failed."), items, ct);
            return;
        }

        var results = status.Results.GroupBy(r => r.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var support = new SchemaSupport(config.SupportsPattern, config.SupportsLengthLimits);
        var answered = 0;
        foreach (var item in items)
        {
            var saved = LlmBatching.Read(item.RequestJson);
            item.UpdatedAt = clock.UtcNow;
            if (saved is null || !results.TryGetValue(item.Id.ToString(), out var result))
            {
                item.Status = LlmBatchItemStatus.Failed;
                item.Error = saved is null ? "The saved request could not be read." : "The batch returned no answer for this request.";
                continue;
            }
            var schemaHash = SchemaLibrary.For(saved.Request.SchemaName, SchemaDialect.Gemini, support).Hash;
            var (answer, error) = await gateway.AcceptBatchAsync(config.Key, config.Id, saved.Request, result, item.PromptHash, schemaHash, ct);
            if (answer is null)
            {
                item.Status = LlmBatchItemStatus.Failed;
                item.Error = Short(error ?? "No answer.");
                continue;
            }
            item.Status = LlmBatchItemStatus.Done;
            item.AnswerJson = answer.Value.ToJsonString();
            item.Model = answer.Model.Length <= 100 ? answer.Model : answer.Model[..100];
            answered++;
        }
        batch.Status = LlmBatchStatus.Done;
        batch.PolledAt = batch.FinishedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        await WakeAsync(items, ct);
        Log.Finished(logger, batch.Id, answered, items.Count - answered);
    }

    private async Task FinishAsync(LlmBatch batch, LlmBatchStatus status, string error, List<LlmBatchItem> items, CancellationToken ct)
    {
        batch.Status = status;
        batch.Error = error;
        batch.PolledAt = batch.FinishedAt = clock.UtcNow;
        await FailAsync(items, error, ct);
        Log.BatchFailed(logger, batch.Id, items.Count);
    }

    private async Task FailAsync(List<LlmBatchItem> items, string error, CancellationToken ct)
    {
        foreach (var item in items)
        {
            item.Status = LlmBatchItemStatus.Failed;
            item.Error = Short(error);
            item.UpdatedAt = clock.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await WakeAsync(items, ct);
    }

    /// <summary>The stages waiting on these items run now instead of at their next check.</summary>
    private async Task WakeAsync(List<LlmBatchItem> items, CancellationToken ct)
    {
        var now = clock.UtcNow;
        foreach (var kind in items.Select(i => i.Kind).Distinct())
        {
            var entities = items.Where(i => i.Kind == kind).Select(i => i.EntityId).ToList();
            await db.PipelineJobs.Where(j => j.Kind == kind && entities.Contains(j.EntityId) && j.Status == PipelineJobStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.RunAfter, now), ct);
        }
    }

    private static string Short(string s) => s.Length <= LlmBatchItem.MaxErrorLength ? s : s[..LlmBatchItem.MaxErrorLength];

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Batch {BatchId} submitted to provider {ProviderId} with {Count} requests.")]
        public static partial void Submitted(ILogger logger, Guid batchId, Guid providerId, int count);

        [LoggerMessage(Level = LogLevel.Warning, Message = "A batch of {Count} requests could not be submitted to provider {ProviderId}; the stages will call directly.")]
        public static partial void SubmitFailed(ILogger logger, Guid providerId, int count);

        [LoggerMessage(Level = LogLevel.Information, Message = "Batch {BatchId} finished: {Answered} answers, {Failed} left for direct calls.")]
        public static partial void Finished(ILogger logger, Guid batchId, int answered, int failed);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Batch {BatchId} failed; its {Count} requests will be sent directly.")]
        public static partial void BatchFailed(ILogger logger, Guid batchId, int count);
    }
}
