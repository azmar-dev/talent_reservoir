namespace TalentReservoir.Application.Abstractions;

/// <summary>S3-compatible object storage (Garage). Moves bytes only: nothing here opens or parses them (CLAUDE.md rule 1).</summary>
public interface IObjectStore
{
    Task PutAsync(string bucket, string key, Stream content, string contentType, CancellationToken ct);
    Task<bool> ExistsAsync(string bucket, string key, CancellationToken ct);

    /// <summary>Reads an object fully; for small objects only (at most <paramref name="maxBytes"/>).</summary>
    Task<byte[]> ReadAllAsync(string bucket, string key, long maxBytes, CancellationToken ct);

    /// <summary>Opens an object for streaming to a client, or null when it does not exist.</summary>
    Task<StoredObject?> OpenAsync(string bucket, string key, CancellationToken ct);

    /// <summary>Removes an object; nothing happens when it does not exist (safe to re-run).</summary>
    Task DeleteAsync(string bucket, string key, CancellationToken ct);
}

public sealed record StoredObject(Stream Content, string ContentType, long Length) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

public static class Buckets
{
    public const string Quarantine = "cv-quarantine";
    public const string Clean = "cv-clean";
    public const string Archive = "cv-archive";
    public const string Media = "media";
}
