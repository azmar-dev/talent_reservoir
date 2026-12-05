using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TalentReservoir.Infrastructure.Files;

/// <summary>
/// zstd level 19, long mode (doc 03 §8) for the cold tier. It only compresses and decompresses bytes we stored
/// ourselves; nothing here looks inside a file (rule 1).
/// </summary>
public static class ArchiveCodec
{
    public const int Level = 19;
    public const int WindowLog = 27; // what `zstd --long` uses (128 MB)
    public const string Suffix = ".zst";

    public static byte[] Compress(ReadOnlySpan<byte> data)
    {
        using var c = new Compressor(Level);
        c.SetParameter(ZSTD_cParameter.ZSTD_c_enableLongDistanceMatching, 1);
        c.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, WindowLog);
        c.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1); // zstd's own frame checksum, on top of our SHA-256 check
        return c.Wrap(data).ToArray();
    }

    /// <summary>Decompresses at most <paramref name="maxBytes"/>; more is treated as damage.</summary>
    public static byte[] Decompress(ReadOnlySpan<byte> data, long maxBytes)
    {
        using var d = new Decompressor();
        d.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, WindowLog);
        var size = Decompressor.GetDecompressedSize(data);
        if (size > (ulong)maxBytes) throw new InvalidDataException("The archived file is larger than allowed.");
        return d.Unwrap(data, (int)Math.Min(maxBytes, int.MaxValue)).ToArray();
    }
}
