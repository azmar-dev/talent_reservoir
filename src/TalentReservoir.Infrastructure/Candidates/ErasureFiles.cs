using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Files;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.Infrastructure.Candidates;

/// <summary>
/// The erasure journal (doc 06 §8): one JSON line per erasure, IDs and hashes only, appended by the Worker to a file
/// outside the database. Backups copy it, and <c>apply-erasures --journal</c> reads it after a restore, because a
/// restored database can be older than an erasure and so not list it.
/// </summary>
public static class ErasureJournal
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record Line(
        Guid Id, Guid OrgId, Guid[] CandidateIds, string[] CandidateCodes, string[] FileSha256s, Guid[] MessageIds,
        string[] MessageKeys, DateTimeOffset ErasedAt, Guid? ErasedBy);

    public static string Format(ErasureEntry e) => JsonSerializer.Serialize(new Line(
        e.Id, e.OrgId, e.CandidateIds, e.CandidateCodes, [.. e.FileSha256s.Select(Convert.ToHexStringLower)], e.MessageIds,
        [.. e.MessageKeys.Select(Convert.ToHexStringLower)], e.ErasedAt, e.ErasedBy), Json);

    /// <summary>A SHA-256 written as 64 hex characters; anything else makes the line invalid (review P11 L4).</summary>
    private static byte[] Hash(string? hex) =>
        hex is { Length: 64 } ? Convert.FromHexString(hex) : throw new FormatException("A hash must be 64 hex characters.");

    /// <summary>Reads a journal; the same erasure may appear more than once (re-applied), the lines are merged by ID.</summary>
    public static async Task<List<ErasureEntry>> ReadAsync(TextReader reader, CancellationToken ct)
    {
        var entries = new Dictionary<Guid, ErasureEntry>();
        var number = 0;
        while (await reader.ReadLineAsync(ct) is { } text)
        {
            number++;
            if (string.IsNullOrWhiteSpace(text)) continue;
            ErasureEntry entry;
            try
            {
                var line = JsonSerializer.Deserialize<Line>(text, Json) ?? throw new JsonException("empty");
                entry = new ErasureEntry
                {
                    Id = line.Id, OrgId = line.OrgId, CandidateIds = line.CandidateIds ?? [], CandidateCodes = line.CandidateCodes ?? [],
                    FileSha256s = [.. (line.FileSha256s ?? []).Select(Hash)], MessageIds = line.MessageIds ?? [],
                    MessageKeys = [.. (line.MessageKeys ?? []).Select(Hash)], ErasedAt = line.ErasedAt, ErasedBy = line.ErasedBy,
                };
            }
            catch (Exception e) when (e is JsonException or FormatException or ArgumentException)
            {
                throw new InvalidDataException($"Erasure journal line {number} is not valid.", e);
            }
            if (entry.Id == Guid.Empty || entry.OrgId == Guid.Empty) throw new InvalidDataException($"Erasure journal line {number} has no ID.");
            if (entries.TryGetValue(entry.Id, out var seen))
            {
                seen.FileSha256s = [.. seen.FileSha256s.Concat(entry.FileSha256s).Distinct(ByteArrayComparer.Instance)];
                seen.MessageIds = [.. seen.MessageIds.Union(entry.MessageIds)];
                seen.MessageKeys = [.. seen.MessageKeys.Concat(entry.MessageKeys).Distinct(ByteArrayComparer.Instance)];
            }
            else entries[entry.Id] = entry;
        }
        return [.. entries.Values];
    }

    public static async Task AppendAsync(string path, ErasureEntry entry, CancellationToken ct)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = Encoding.UTF8.GetBytes(Format(entry) + "\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
        stream.Flush(flushToDisk: true); // the journal outlives a crash right after the erasure
    }
}

/// <summary>
/// Deletes an erased candidate's file bytes from every bucket, then writes the journal line (entity: erasure_log row).
/// A hash whose file row exists again was received anew after the erasure (a new submission) and is kept.
/// Idempotent: deleting a missing object is fine, and the journal tolerates repeated lines.
/// </summary>
public sealed class ErasureFilesStage(AppDbContext db, FileStorage files, ITenantContext tenant, TalentReservoirSettings settings, IClock clock)
    : IPipelineStage
{
    public string Kind => PipelineKinds.ErasureFiles;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var entry = await db.ErasureLog.SingleOrDefaultAsync(e => e.Id == entityId, ct);
        if (entry is null) return StageOutcome.Done;
        if (settings.ErasureJournalPath is not { } journal)
            return StageOutcome.Retry("The erasure journal is not configured (TALENT_RESERVOIR_ERASURE_JOURNAL); see the runbook.");

        var shas = entry.FileSha256s.ToList();
        var received = await db.StoredFiles.Where(f => shas.Contains(f.Sha256)).Select(f => f.Sha256).ToListAsync(ct);
        foreach (var sha in shas.Except(received, ByteArrayComparer.Instance))
            await files.DeleteBytesAsync(tenant.OrgId, sha, ct);

        if (entry.FilesDeletedAt is null)
        {
            await ErasureJournal.AppendAsync(journal, entry, ct);
            entry.FilesDeletedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return StageOutcome.Done;
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask; // the nightly pass queues it again
}
