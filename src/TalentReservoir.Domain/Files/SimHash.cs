namespace TalentReservoir.Domain.Files;

/// <summary>
/// 64-bit SimHash over word 3-shingles of normalized text (doc 03 §5.3): near-identical CVs differ in a few bits.
/// The input is the extractor's <c>text_normalized</c> (already NFKC, case-folded, punctuation removed).
/// </summary>
public static class SimHash
{
    public static long Compute(string normalizedText)
    {
        var words = normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return 0;
        Span<int> weights = stackalloc int[64];
        var shingle = Math.Min(3, words.Length);
        for (var i = 0; i + shingle <= words.Length; i++)
        {
            var h = Fnv1a(words.AsSpan(i, shingle));
            for (var bit = 0; bit < 64; bit++) weights[bit] += ((h >> bit) & 1) == 1 ? 1 : -1;
        }
        ulong result = 0;
        for (var bit = 0; bit < 64; bit++)
            if (weights[bit] > 0) result |= 1UL << bit;
        return unchecked((long)result);
    }

    public static int Distance(long a, long b) => System.Numerics.BitOperations.PopCount(unchecked((ulong)(a ^ b)));

    private static ulong Fnv1a(ReadOnlySpan<string> words)
    {
        var hash = 14695981039346656037UL;
        foreach (var word in words)
        {
            foreach (var ch in word)
            {
                hash = (hash ^ (byte)ch) * 1099511628211UL;
                hash = (hash ^ (byte)(ch >> 8)) * 1099511628211UL;
            }
            hash = (hash ^ 0x20) * 1099511628211UL;
        }
        // Final avalanche (splitmix64) so similar shingles do not share bit patterns.
        hash ^= hash >> 30; hash *= 0xbf58476d1ce4e5b9UL;
        hash ^= hash >> 27; hash *= 0x94d049bb133111ebUL;
        return hash ^ (hash >> 31);
    }
}
