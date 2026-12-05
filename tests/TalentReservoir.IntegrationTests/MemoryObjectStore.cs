using System.Collections.Concurrent;
using TalentReservoir.Application.Abstractions;

namespace TalentReservoir.IntegrationTests;

/// <summary>An in-memory <see cref="IObjectStore"/> for tests that do not need Garage.</summary>
public sealed class MemoryObjectStore : IObjectStore
{
    private readonly ConcurrentDictionary<string, byte[]> _objects = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _written = new();

    /// <summary>Makes an object look written <paramref name="age"/> ago (orphan sweep tests).</summary>
    public void Age(string bucket, string key, TimeSpan age) => _written[$"{bucket}/{key}"] = DateTimeOffset.UtcNow - age;

    /// <summary>Every object as <c>bucket/key</c>.</summary>
    public IEnumerable<string> AllKeys => _objects.Keys;
    public IEnumerable<string> Keys(string bucket) => _objects.Keys.Where(k => k.StartsWith(bucket + "/", StringComparison.Ordinal)).Select(k => k[(bucket.Length + 1)..]);
    public bool Has(string bucket, string key) => _objects.ContainsKey($"{bucket}/{key}");
    public byte[] Get(string bucket, string key) => _objects[$"{bucket}/{key}"];
    public void Set(string bucket, string key, byte[] bytes)
    {
        _objects[$"{bucket}/{key}"] = bytes;
        _written[$"{bucket}/{key}"] = DateTimeOffset.UtcNow;
    }

    public async Task PutAsync(string bucket, string key, Stream content, string contentType, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        _objects[$"{bucket}/{key}"] = ms.ToArray();
        _written[$"{bucket}/{key}"] = DateTimeOffset.UtcNow;
    }

    public Task<bool> ExistsAsync(string bucket, string key, CancellationToken ct) => Task.FromResult(Has(bucket, key));

    public Task<byte[]> ReadAllAsync(string bucket, string key, long maxBytes, CancellationToken ct)
    {
        if (!_objects.TryGetValue($"{bucket}/{key}", out var bytes)) throw new FileNotFoundException("No such object.", key);
        return bytes.LongLength > maxBytes ? throw new InvalidOperationException("Too large.") : Task.FromResult(bytes);
    }

    public Task<StoredObject?> OpenAsync(string bucket, string key, CancellationToken ct) =>
        Task.FromResult(_objects.TryGetValue($"{bucket}/{key}", out var b) ? new StoredObject(new MemoryStream(b, writable: false), "application/octet-stream", b.Length) : null);

    public Task DeleteAsync(string bucket, string key, CancellationToken ct)
    {
        _objects.TryRemove($"{bucket}/{key}", out _);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<StoredObjectInfo> ListAsync(string bucket, string prefix,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        foreach (var k in Keys(bucket).Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
            yield return new StoredObjectInfo(k, _written.GetValueOrDefault($"{bucket}/{k}", DateTimeOffset.UtcNow));
    }
}
