using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Jobs;

/// <summary>A job code found in free text (an email subject). Resolving it to a job is the caller's business.</summary>
public sealed record JobCodeMatch(string Prefix, int Year, int Seq, char? Check, bool CheckValid)
{
    public string Canonical => JobCode.Format(Prefix, Year, Seq);
}

/// <summary>
/// Finds job codes in email subjects (doc 02 §Job code): case-insensitive, tolerant of brackets, spaces,
/// underscores and missing dashes, and of Arabic-Indic digits, full-width characters, Unicode dashes and
/// bidi marks (normalized first). A check character is taken only when it stands alone, so in
/// <c>JOB-2026-0042 Accountant</c> the "A" is not one.
/// </summary>
public static class JobCodeMatcher
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);
    private static readonly ConcurrentDictionary<string, Regex> Patterns = new(StringComparer.Ordinal);

    /// <summary>Subjects longer than this are cut (a subject is short; this bounds the regex work).</summary>
    public const int MaxInputLength = 2000;

    public static IReadOnlyList<JobCodeMatch> Find(string? text, IEnumerable<string> prefixes)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var regex = PatternFor(prefixes);
        if (regex is null) return [];
        var input = Normalize(text.Length > MaxInputLength ? text[..MaxInputLength] : text);

        var found = new List<JobCodeMatch>();
        try
        {
            foreach (Match m in regex.Matches(input))
            {
                if (Interpret(m) is not { } match) continue;
                // The same job written twice ("RE: JOB-2026-0042 ... JOB-2026-0042-K"): keep one, preferring a valid check.
                var same = found.FindIndex(f => f.Prefix == match.Prefix && f.Year == match.Year && f.Seq == match.Seq);
                if (same < 0) found.Add(match);
                else if (match.CheckValid && !found[same].CheckValid) found[same] = match;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Pathological input: report what was found so far rather than nothing at all.
        }
        return found;
    }

    private static JobCodeMatch? Interpret(Match m)
    {
        var prefix = m.Groups["prefix"].Value.ToUpperInvariant();
        var year = int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture);
        if (year is < JobCode.MinYear or > JobCode.MaxYear) return null;
        var digits = m.Groups["seq"].Value;
        var check = m.Groups["check"].Success ? char.ToUpperInvariant(m.Groups["check"].Value[0]) : (char?)null;

        // Digits run together ("JOB202600421", "JOB-2026-00421"): the last digit may be the check character.
        // Only a run of 5+ digits is split, because issued codes always have at least 4 sequence digits.
        if (check is { } c && char.IsAsciiDigit(c) && m.Groups["sep"].Length == 0)
        {
            digits += c;
            check = null;
        }
        if (check is null && digits.Length >= 5)
        {
            var seqPart = digits[..^1];
            var last = digits[^1];
            if (seqPart.Length <= 6 && Seq(seqPart) is { } s1 && JobCode.IsValidCheck(year, s1, last))
                return new JobCodeMatch(prefix, year, s1, last, true);
            if (digits.Length > 6)
                return Seq(seqPart) is { } s2 ? new JobCodeMatch(prefix, year, s2, last, false) : null;
        }
        if (Seq(digits) is not { } seq) return null;
        return new JobCodeMatch(prefix, year, seq, check, check is { } k && JobCode.IsValidCheck(year, seq, k));
    }

    private static int? Seq(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v is >= 1 and <= JobCode.MaxSeq ? v : null;

    private static Regex? PatternFor(IEnumerable<string> prefixes)
    {
        var list = prefixes.Select(p => p.Trim().ToUpperInvariant()).Where(p => JobCode.Prefix().IsMatch(p))
            .Distinct(StringComparer.Ordinal).OrderByDescending(p => p.Length).ThenBy(p => p, StringComparer.Ordinal).ToList();
        if (list.Count == 0) return null;
        var key = string.Join('|', list);
        if (Patterns.Count > 64 && !Patterns.ContainsKey(key)) Patterns.Clear(); // bounded cache (review L6)
        return Patterns.GetOrAdd(key, k => new Regex(
            // [0-9] (not \d) so only ASCII digits match; other digit systems are normalized beforehand.
            $@"(?<![A-Z0-9])(?<prefix>{k})[\s\-_]*(?<year>[0-9]{{4}})[\s\-_]*(?<seq>[0-9]{{1,6}})(?:(?<sep>[\s\-_]*)(?<check>[0-9A-Z]))?(?![A-Z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, Timeout));
    }

    /// <summary>
    /// NFKC (full-width letters and digits become ASCII), Arabic-Indic and Persian digits become ASCII,
    /// Unicode dashes become '-', and invisible format characters (bidi marks, zero-width, soft hyphen,
    /// tatweel) are removed.
    /// </summary>
    public static string Normalize(string text)
    {
        var s = text.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case >= '٠' and <= '٩': sb.Append((char)('0' + (ch - '٠'))); break;
                case >= '۰' and <= '۹': sb.Append((char)('0' + (ch - '۰'))); break;
                case >= '‐' and <= '―' or '−' or '﹘' or '﹣': sb.Append('-'); break;
                case 'ـ' or '­' or '؜' or '﻿' or (>= '​' and <= '‏') or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩'):
                    break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }
}
