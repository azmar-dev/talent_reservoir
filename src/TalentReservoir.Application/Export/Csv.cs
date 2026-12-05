using System.Text;

namespace TalentReservoir.Application.Export;

/// <summary>
/// CSV for spreadsheets (RFC 4180, CRLF, UTF-8 with BOM so Excel reads non-Latin text). Every cell is neutralised
/// against formula injection (doc 06 §9): CV-derived text is attacker-controlled, so a cell that starts with
/// <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, a tab or a carriage return gets a leading apostrophe.
/// </summary>
public static class Csv
{
    public static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    // Also the full-width forms, which some spreadsheets fold to the ASCII ones.
    private static readonly char[] FormulaStarts = ['=', '+', '-', '@', '\t', '\r', '\n', '\uFF1D', '\uFF0B', '\uFF0D', '\uFF20'];

    /// <summary>
    /// One cell, neutralised and always quoted. Quoting every cell keeps a <c>;</c> or tab inside text from starting a
    /// new cell in locales where spreadsheets split CSV on <c>;</c> (review B-M1).
    /// </summary>
    public static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        // Spreadsheets may ignore leading blanks or invisible marks before evaluating: look past all of them.
        var first = value.AsSpan().IndexOfAnyExcept(Invisible);
        if (first >= 0 && Array.IndexOf(FormulaStarts, value[first]) >= 0) value = "'" + value;
        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static readonly System.Buffers.SearchValues<char> Invisible = System.Buffers.SearchValues.Create(InvisibleChars());

    private static string InvisibleChars()
    {
        var sb = new StringBuilder();
        for (var c = 0; c <= char.MaxValue; c++)
        {
            var ch = (char)c;
            if (ch is '\t' or '\r' or '\n') continue; // formula starts themselves
            if (char.IsWhiteSpace(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format) sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>One line, ending with CRLF.</summary>
    public static string Row(IEnumerable<string?> cells) => string.Join(',', cells.Select(Cell)) + "\r\n";

    /// <summary>A whole document: BOM, header, rows.</summary>
    public static byte[] Document(IReadOnlyList<string> header, IEnumerable<IReadOnlyList<string?>> rows)
    {
        var sb = new StringBuilder();
        sb.Append(Row(header));
        foreach (var row in rows) sb.Append(Row(row));
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        return [.. Bom, .. body];
    }
}
