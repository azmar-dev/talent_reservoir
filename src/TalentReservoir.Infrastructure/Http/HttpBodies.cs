namespace TalentReservoir.Infrastructure.Http;

/// <summary>Reads a response body with a hard size cap, whether or not the server sent a Content-Length.</summary>
public static class HttpBodies
{
    /// <returns>The body, or null when it is larger than <paramref name="maxBytes"/> (reading stops at the cap).</returns>
    public static async Task<byte[]?> ReadBoundedAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
