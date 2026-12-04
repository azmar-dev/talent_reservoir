using System.Text;
using System.Text.Unicode;

namespace TalentReservoir.Domain.Files;

/// <summary>An allowed outer file type, decided from the leading bytes only (doc 03 §2).</summary>
/// <param name="Extension">The extension stored and used for downloads: from the bytes, never from the attacker's file
/// name (review M4). Null for Office containers until the extractor has said what is inside.</param>
public sealed record DetectedType(string Mime, string Family, string? Extension);

/// <summary>
/// Magic-byte allow-list. Only the outer signature is read here: the .NET side never opens or parses a file
/// (CLAUDE.md rule 1). What is inside a ZIP or OLE2 container (DOCX vs DOCM, ODT, encrypted) is decided by the
/// extractor in its sandbox, after ClamAV.
/// </summary>
public static class FileSignature
{
    /// <summary>How many leading bytes <see cref="Detect"/> looks at.</summary>
    public const int HeadLength = 8192;

    private static readonly byte[] Ole2 = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] Elf = [0x7F, 0x45, 0x4C, 0x46];
    private static readonly byte[] MachOFat = [0xCA, 0xFE, 0xBA, 0xBE];
    private static readonly byte[] MachO64 = [0xCF, 0xFA, 0xED, 0xFE];
    private static readonly byte[] Utf16Le = [0xFF, 0xFE];
    private static readonly byte[] Utf16Be = [0xFE, 0xFF];

    /// <summary>The allowed type, or null for anything else (<see cref="RejectReasons.UnsupportedType"/>).</summary>
    public static DetectedType? Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length == 0 || IsDenied(head)) return null; // first: a polyglot (MZ... %PDF-) is never a PDF (review M4)
        if (head.StartsWith("PK\x03\x04"u8)) return new("application/zip", "office", null);             // DOCX, ODT (checked in the sandbox)
        if (head.StartsWith(Ole2)) return new("application/x-ole-storage", "office", null); // DOC
        if (head.StartsWith("{\\rtf"u8)) return new("application/rtf", "office", "rtf");
        if (head[..Math.Min(head.Length, 1024)].IndexOf("%PDF-"u8) >= 0) return new("application/pdf", "pdf", "pdf");
        if (head.StartsWith(Jpeg)) return new("image/jpeg", "image", "jpg");
        if (head.StartsWith(Png)) return new("image/png", "image", "png");
        if (head.StartsWith("II*\0"u8) || head.StartsWith("MM\0*"u8)) return new("image/tiff", "image", "tiff");
        if (head.Length >= 12 && head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return new("image/webp", "image", "webp");
        return LooksLikeText(head) ? new("text/plain", "text", "txt") : null;
    }

    /// <summary>Executables and scripts, and image formats outside the allow-list that could otherwise pass as text.</summary>
    private static bool IsDenied(ReadOnlySpan<byte> head) =>
        head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8) || head.StartsWith("MZ"u8) || head.StartsWith(Elf) || head.StartsWith("#!"u8)
        || head.StartsWith(MachOFat) || head.StartsWith(MachO64);

    /// <summary>UTF-8 (BOM optional) or UTF-16 with a BOM, no NUL bytes, almost no control characters.</summary>
    private static bool LooksLikeText(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(Utf16Le) || head.StartsWith(Utf16Be)) return head.Length >= 4;
        if (head.IndexOf((byte)0) >= 0) return false;
        // A cut at the end of the window may split a character: ignore up to 3 trailing bytes.
        var sample = head;
        for (var cut = 0; cut <= 3 && sample.Length > 0; cut++)
        {
            if (Utf8.IsValid(sample)) break;
            sample = sample[..^1];
        }
        if (sample.Length == 0 || !Utf8.IsValid(sample)) return false;
        var text = Encoding.UTF8.GetString(sample);
        var controls = text.Count(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t' and not '\f');
        return text.Trim().Length > 0 && controls <= text.Length / 100;
    }
}
