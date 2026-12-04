using System.Globalization;
using System.Text;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// Makes provider text (subjects, senders, file names) safe to store and show (review H1, L7): removes control
/// and bidi/invisible format characters, replaces lone surrogates (Postgres rejects invalid UTF-8) and cuts at a
/// whole character, never inside a surrogate pair.
/// </summary>
public static class MailText
{
    public static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var rune in Enumerate(value))
        {
            if (Rune.IsControl(rune) && rune.Value is not ('\n' or '\r' or '\t')) continue;
            if (IsInvisibleFormat(rune)) continue;
            if (sb.Length + rune.Utf16SequenceLength > maxLength) break;
            sb.Append(rune.ToString());
        }
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>Runes, with each lone surrogate replaced by U+FFFD.</summary>
    private static IEnumerable<Rune> Enumerate(string s)
    {
        var i = 0;
        while (i < s.Length)
        {
            if (Rune.DecodeFromUtf16(s.AsSpan(i), out var rune, out var used) != System.Buffers.OperationStatus.Done)
            {
                rune = Rune.ReplacementChar;
                used = 1;
            }
            yield return rune;
            i += used;
        }
    }

    /// <summary>Bidi overrides/isolates, zero-width characters and similar marks that can disguise text.</summary>
    private static bool IsInvisibleFormat(Rune r) =>
        Rune.GetUnicodeCategory(r) == UnicodeCategory.Format && r.Value is not 0x200C and not 0x200D; // keep ZWNJ/ZWJ (Persian, Kurdish, emoji)
}
