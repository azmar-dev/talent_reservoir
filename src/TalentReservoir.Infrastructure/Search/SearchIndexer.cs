using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Search;

/// <summary>Another writer (a rebuild) holds the index lock.</summary>
public sealed class SearchIndexBusyException() : Exception("The search index is being rebuilt; try again shortly.");

/// <summary>
/// One writer to the index at a time, across processes (the Worker's indexer, the rebuild jobs): a Postgres session
/// advisory lock held on its own unpooled connection and released explicitly (review L4). A rebuild holds it
/// throughout, so outbox changes wait and are applied to the new index after the swap instead of to the old one.
/// </summary>
public sealed class SearchIndexLock : IAsyncDisposable
{
    private const long Key = 0x7452_5345_4152_4348; // "tRSEARCH"
    private readonly NpgsqlConnection _connection;

    private SearchIndexLock(NpgsqlConnection connection) => _connection = connection;

    public static async Task<SearchIndexLock?> TryAcquireAsync(string connectionString, CancellationToken ct)
    {
        // Unpooled: closing the connection ends the session, so the lock can never linger in an idle pooled session.
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(@k)", connection);
            cmd.Parameters.AddWithValue("k", Key);
            if ((bool)(await cmd.ExecuteScalarAsync(ct))!) return new SearchIndexLock(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        await connection.DisposeAsync();
        return null;
    }

    /// <summary>Waits up to <paramref name="wait"/> (polling), then throws <see cref="SearchIndexBusyException"/> (review M2).</summary>
    public static async Task<SearchIndexLock> AcquireAsync(string connectionString, TimeSpan wait, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + wait;
        while (true)
        {
            if (await TryAcquireAsync(connectionString, ct) is { } gate) return gate;
            if (DateTimeOffset.UtcNow >= deadline) throw new SearchIndexBusyException();
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", _connection);
            cmd.Parameters.AddWithValue("k", Key);
            await cmd.ExecuteScalarAsync();
        }
        catch (NpgsqlException)
        {
            // closing the unpooled session below releases it anyway
        }
        await _connection.DisposeAsync();
    }
}

/// <summary>
/// Index settings and synonyms (doc 05 §3/§4): applied when the index is created, and re-applied whenever their hash
/// changes (checked at start and every minute, so skill merges reach the synonyms).
/// </summary>
public sealed partial class SearchIndexSettings(IServiceScopeFactory scopes, MeiliClient meili, ILogger<SearchIndexSettings> logger) : IDisposable
{
    public void Dispose() => _gate.Dispose();

    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, string> _applied = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _checkedAt = DateTimeOffset.MinValue;
    private bool _searchKeyEnsured;

    /// <summary>Settings for an index; synonyms come from every org's skills catalogue (vocabulary only, no candidate data).</summary>
    public async Task<Dictionary<string, string[]>> SynonymsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // System read across orgs (allow-listed): skill names grouped by their canonical skill.
        var rows = await db.Database.SqlQuery<SkillName>($"""
            SELECT coalesce(canonical_id, id) AS group_id, name FROM skills
            WHERE coalesce(canonical_id, id) IN (SELECT canonical_id FROM skills WHERE canonical_id IS NOT NULL)
            ORDER BY 1 LIMIT 50000
            """).ToListAsync(ct);
        var groups = rows.GroupBy(r => r.GroupId).Select(g => (IReadOnlyCollection<string>)g.Select(r => r.Name).ToList())
            .Concat(SearchSchema.CuratedGroups.Select(g => (IReadOnlyCollection<string>)g));
        return SearchSchema.SynonymMap(groups);
    }

    /// <summary>Creates the index if needed and applies the settings when they changed (or when forced).</summary>
    public async Task EnsureAsync(string uid, bool force, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!force && _applied.ContainsKey(uid) && now - _checkedAt < CheckEvery) return;
            var settings = SearchSchema.Settings(await SynonymsAsync(ct));
            var hash = SearchSchema.Hash(settings);
            _checkedAt = now;
            if (!force && _applied.TryGetValue(uid, out var current) && current == hash) return;
            if (!await meili.IndexExistsAsync(uid, ct)) await meili.CreateIndexAsync(uid, ct);
            if (!_searchKeyEnsured)
            {
                await meili.EnsureSearchKeyAsync(ct);
                _searchKeyEnsured = true;
            }
            await meili.WaitAsync(await meili.UpdateSettingsAsync(uid, settings, ct), ct, TimeSpan.FromMinutes(30));
            _applied[uid] = hash;
            Log.SettingsApplied(logger, uid, hash);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets what was applied (after a swap or an index deletion).</summary>
    public void Forget(string uid)
    {
        _gate.Wait();
        try { _applied.Remove(uid); }
        finally { _gate.Release(); }
    }

    private sealed record SkillName(Guid GroupId, string Name);

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Search index {Index} settings applied ({Hash}).")]
        public static partial void SettingsApplied(ILogger logger, string index, string hash);
    }
}

/// <summary>
/// Drains <c>search_outbox</c> into the index (doc 05 §4): coalesces by candidate, builds documents from Postgres per org
/// (under that org's tenant context), writes them, waits for Meili's task, then deletes exactly the rows it read. Rows
/// committed meanwhile stay for the next pass. Safe to re-run (rule 10): a document always reflects the candidate now.
/// </summary>
public sealed partial class SearchIndexer(
    IServiceScopeFactory scopes, MeiliClient meili, SearchIndexSettings indexSettings, TalentReservoirSettings settings, IClock clock,
    ILogger<SearchIndexer> logger)
{
    public const int BatchSize = 500;
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);

    /// <summary>One pass; returns the number of candidates handled (0 when idle or when another writer holds the lock).</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var gate = await SearchIndexLock.TryAcquireAsync(settings.DbApp, ct);
        if (gate is null) return 0;

        List<OutboxGroup> groups;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // System read across orgs (allow-listed): routing columns only; each org is then handled under its own tenant.
            groups = await db.Database.SqlQuery<OutboxGroup>($"""
                SELECT org_id, entity_id, array_agg(id) AS ids FROM search_outbox
                GROUP BY org_id, entity_id ORDER BY min(id) LIMIT {BatchSize}
                """).ToListAsync(ct);
        }
        if (groups.Count == 0) return 0;

        await indexSettings.EnsureAsync(SearchSchema.Index, force: false, ct);
        foreach (var org in groups.GroupBy(g => g.OrgId))
            await IndexOrgAsync(org.Key, org.ToList(), ct);
        return groups.Count;
    }

    private async Task IndexOrgAsync(Guid orgId, List<OutboxGroup> groups, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(orgId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var builder = scope.ServiceProvider.GetRequiredService<CandidateDocumentBuilder>();
        var (documents, missing) = await builder.BuildAsync(groups.Select(g => g.EntityId).ToList(), clock.UtcNow.ToUnixTimeMilliseconds(), ct);

        await WriteAsync(SearchSchema.Index, documents, MeiliClient.DefaultTaskTimeout, ct);
        // Scoped to the org as well as the ids: a wrong outbox row can never delete another org's document (review L6).
        if (missing.Count > 0)
            await meili.WaitAsync(await meili.DeleteByFilterAsync(SearchSchema.Index,
                $"org_id = {CandidateSearch.Quote(orgId.ToString())} AND id IN [{string.Join(", ", missing.Select(m => CandidateSearch.Quote(m.ToString())))}]", ct), ct);

        var ids = groups.SelectMany(g => g.Ids).ToArray();
        await db.SearchOutbox.Where(e => ids.Contains(e.Id)).ExecuteDeleteAsync(ct);
        Log.Indexed(logger, orgId, documents.Count, missing.Count);
    }

    /// <summary>
    /// Writes documents; when Meili rejects the batch for a document-specific reason, retries one by one and skips (logging
    /// the id) only the documents it rejects, so one bad document cannot block the queue or a rebuild. Any other failure
    /// (disk full, internal error) is rethrown, so nothing is dropped (review L5).
    /// </summary>
    public async Task WriteAsync(string index, IReadOnlyList<System.Text.Json.Nodes.JsonObject> documents, TimeSpan timeout, CancellationToken ct)
    {
        if (documents.Count == 0) return;
        try
        {
            await meili.WaitAsync(await meili.AddOrReplaceAsync(index, [.. documents.Select(d => (System.Text.Json.Nodes.JsonNode)d.DeepClone())], ct), ct, timeout);
        }
        catch (MeiliException e) when (DocumentSpecific(e.TaskErrorCode) && documents.Count > 1)
        {
            foreach (var document in documents)
            {
                try
                {
                    await meili.WaitAsync(await meili.AddOrReplaceAsync(index, [document.DeepClone()], ct), ct, timeout);
                }
                catch (MeiliException single) when (DocumentSpecific(single.TaskErrorCode))
                {
                    Log.DocumentRejected(logger, document["id"]!.GetValue<string>(), single.TaskErrorCode!);
                }
            }
        }
        catch (MeiliException single) when (DocumentSpecific(single.TaskErrorCode))
        {
            Log.DocumentRejected(logger, documents[0]["id"]!.GetValue<string>(), single.TaskErrorCode!);
        }
    }

    public static bool DocumentSpecific(string? code) =>
        code is not null && (code.StartsWith("invalid_document", StringComparison.Ordinal) || code.StartsWith("missing_document", StringComparison.Ordinal)
                             || code == "document_fields_limit_reached" || code == "invalid_vectors");

    /// <summary>The Worker loop: a pass every <see cref="Poll"/> when idle, back-to-back while there is work, backing off on errors.</summary>
    public async Task RunLoopAsync(CancellationToken ct)
    {
        var failures = 0;
        try
        {
            await indexSettings.EnsureAsync(SearchSchema.Index, force: false, ct); // on start: index, settings and the API's search key
        }
        catch (Exception e) when (e is MeiliException or HttpRequestException)
        {
            Log.PassFailed(logger, e.GetType().Name, e.Message);
        }
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var handled = await RunOnceAsync(ct);
                failures = 0;
                if (handled >= BatchSize) continue;
                delay = Poll;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                failures++;
                Log.PassFailed(logger, e.GetType().Name, e is MeiliException ? e.Message : null);
                delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures, 5))));
            }
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private sealed record OutboxGroup(Guid OrgId, Guid EntityId, long[] Ids);

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Debug, Message = "Search index: org {OrgId}, {Upserts} upserted, {Deletes} deleted.")]
        public static partial void Indexed(ILogger logger, Guid orgId, int upserts, int deletes);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Search index rejected candidate {CandidateId} ({Code}); skipped until the next reindex.")]
        public static partial void DocumentRejected(ILogger logger, string candidateId, string code);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Search indexer pass failed ({Error}: {Detail}); retrying.")]
        public static partial void PassFailed(ILogger logger, string error, string? detail);
    }
}
