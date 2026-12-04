using System.Text;
using System.Text.RegularExpressions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Infrastructure.Candidates;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>
/// The only way CV text reaches an <see cref="ILlmProvider"/> (doc 04 §3). Always removes emails (also spaced or spelled
/// out), phone numbers, URLs (LinkedIn and GitHub leave a marker), national-ID-like numbers, dates of birth, labelled
/// personal lines (address, passport, messenger handles) and street addresses, for every provider (rule 3).
/// <para>Fails closed: if any pattern times out or the phone parser fails, <see cref="Redact"/> throws and nothing is
/// sent (the pipeline step retries, then fails). The extra name redaction for TrainingAllowed providers and the
/// scoring profile come with Phase 6.</para>
/// </summary>
public static partial class LlmInputBuilder
{
    public const int MaxExtractionChars = 24_000;

    /// <param name="candidateName">For TrainingAllowed providers: replaced with [CANDIDATE] (doc 04 §3.3).</param>
    /// <param name="strict">Org setting "strict redaction": also current employers as [EMPLOYER_n] (TrainingAllowed only).</param>
    public static string ForExtraction(string text, string? defaultRegion, LlmDataPolicy policy, string? candidateName = null, bool strict = false)
    {
        // Name words are taken before redaction: the email local part is one of their sources (doc 04 §3.3).
        var names = policy == LlmDataPolicy.TrainingAllowed
            ? string.Join(' ', new[] { candidateName, NameHeuristic.FromEmails(ContactScanner.Emails(text).Select(e => e.Normalized)) }.OfType<string>())
            : null;
        return ForPolicy(text, defaultRegion, policy, names, strict, MaxExtractionChars);
    }

    /// <summary>Contacts always; for TrainingAllowed also the given name words and, if strict, current employers.</summary>
    public static string ForPolicy(string text, string? defaultRegion, LlmDataPolicy policy, string? names, bool strict, int maxChars)
    {
        // Redact before cutting, so nothing is split at the cut into an unrecognisable half.
        var redacted = Redact(text, defaultRegion);
        if (policy == LlmDataPolicy.TrainingAllowed)
        {
            redacted = NameHeuristic.Redact(redacted, names);
            if (strict) redacted = RedactCurrentEmployers(redacted);
        }
        return redacted.Length <= maxChars ? redacted : redacted[..maxChars];
    }

    /// <exception cref="RegexMatchTimeoutException">The text could not be fully checked: do not send it.</exception>
    /// <summary>
    /// "… at Company" / "… @ Company" on lines that say Present, Current or Now become [EMPLOYER_n], every mention of
    /// that company too. A heuristic: layouts that put the company elsewhere are not caught (ADR 0012).
    /// </summary>
    public static string RedactCurrentEmployers(string text)
    {
        var employers = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            if (!CurrentLine().IsMatch(line)) continue;
            foreach (Match m in AtCompany().Matches(line))
            {
                var name = m.Groups["c"].Value.Trim();
                if (name.Length >= 3 && !employers.Contains(name, StringComparer.OrdinalIgnoreCase)) employers.Add(name);
            }
        }
        for (var i = 0; i < employers.Count; i++)
            text = Regex.Replace(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(employers[i]) + @"(?![\p{L}\p{N}])", $"[EMPLOYER_{i + 1}]",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return text;
    }

    [GeneratedRegex(@"(?i)\b(?:present|current|currently|now|to date|ongoing)\b", RegexOptions.CultureInvariant, 250)]
    private static partial Regex CurrentLine();

    [GeneratedRegex(@"(?:\s(?:at|@)\s+)(?<c>\p{Lu}[\p{L}\p{N}&.'’-]*(?:\s+(?:&\s+)?\p{Lu}[\p{L}\p{N}&.'’-]*){0,4})", RegexOptions.CultureInvariant, 250)]
    private static partial Regex AtCompany();

    public static string Redact(string text, string? defaultRegion)
    {
        if (text.Length > ContactScanner.MaxInput) text = text[..ContactScanner.MaxInput];
        var spans = new List<(int Start, int Length, string Marker)>();
        foreach (var c in ContactScanner.Emails(text, strict: true)) spans.Add((c.Start, c.Length, "[EMAIL]"));
        foreach (var (start, length) in ContactScanner.ObfuscatedEmails(text)) spans.Add((start, length, "[EMAIL]"));
        foreach (var (start, length, host) in ContactScanner.Urls(text))
            spans.Add((start, length, host.EndsWith("linkedin.com", StringComparison.Ordinal) ? "[LINKEDIN]"
                : host.EndsWith("github.com", StringComparison.Ordinal) ? "[GITHUB]" : "[URL]"));
        foreach (var c in ContactExtractor.FindPhones(text, defaultRegion, strict: true)) spans.Add((c.Start, c.Length, "[PHONE]"));
        AddMatches(spans, text, LabelledValue(), "[REDACTED]");
        AddMatches(spans, text, BirthDate(), "[REDACTED]");
        AddMatches(spans, text, StreetAddress(), "[ADDRESS]");
        AddMatches(spans, text, Postcode(), "[ADDRESS]");
        AddMatches(spans, text, PhoneLike(), "[PHONE]", LooksLikePhone);
        AddMatches(spans, text, LongNumber(), "[NUMBER]");

        // Overlapping spans: the earliest start wins, then the longest; a later span that runs past it extends it.
        var sb = new StringBuilder(text.Length);
        var pos = 0;
        foreach (var (start, length, marker) in spans.OrderBy(s => s.Start).ThenByDescending(s => s.Length))
        {
            if (start < pos)
            {
                pos = Math.Max(pos, start + length);
                continue;
            }
            sb.Append(text, pos, start - pos).Append(marker);
            pos = start + length;
        }
        if (pos < text.Length) sb.Append(text, pos, text.Length - pos);
        return sb.ToString();
    }

    private static void AddMatches(List<(int, int, string)> spans, string text, Regex pattern, string marker, Func<string, bool>? accept = null)
    {
        foreach (Match m in pattern.Matches(text)) // a timeout propagates: fail closed
        {
            var g = m.Groups["v"].Success ? m.Groups["v"] : (Group)m;
            if (g.Length > 0 && (accept is null || accept(g.Value))) spans.Add((g.Index, g.Length, marker));
        }
    }

    /// <summary>8–15 digits that are not a date or a range of years ("2015 - 2019", "01.2015 – 03.2019").</summary>
    internal static bool LooksLikePhone(string value)
    {
        var groups = DigitGroup().Matches(value).Select(m => m.Value).ToList();
        var digits = groups.Sum(g => g.Length);
        if (digits is < 8 or > 15) return false;
        if (value.TrimStart().StartsWith('+')) return true; // "+44 20 2019 2020": international, never a date
        var years = groups.Count(g => g.Length == 4 && (g.StartsWith("19", StringComparison.Ordinal) || g.StartsWith("20", StringComparison.Ordinal)));
        var isDate = years >= 1 && groups.All(g => g.Length <= 2 || (g.Length == 4 && (g.StartsWith("19", StringComparison.Ordinal) || g.StartsWith("20", StringComparison.Ordinal))));
        return !isDate;
    }

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DigitGroup();

    /// <summary>A personal label anywhere on a line, with ":" "-" or "=": the value up to the next separator or line end.</summary>
    [GeneratedRegex(@"(?i)(?<![\p{L}])(?:date\s+of\s+birth|d\.?o\.?b\.?|birth\s*date|birthday|born|place\s+of\s+birth|age|address|home\s+address|postal\s+address|residence|street|national\s+id|id\s*(?:no\.?|number|card)|passport(?:\s+(?:no\.?|number))?|social\s+security|ssn|skype|whatsapp|telegram|viber|signal|wechat|twitter|instagram|facebook|tiktok|x\.com)[ \t]*[:\-–=][ \t]*(?<v>[^\r\n|;•]{1,120})",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LabelledValue();

    /// <summary>"Born 1 February 1990", "born on 01/02/1990": a birth keyword followed by a date, with no colon.</summary>
    [GeneratedRegex(@"(?i)(?<![\p{L}])(?:born|birth|d\.?o\.?b\.?)\s+(?:on\s+|in\s+)?(?<v>\d{1,4}[\s./-]+(?:\d{1,2}|[a-z]{3,9})[\s./,-]+\d{2,4})",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BirthDate();

    /// <summary>"12 Main Street", "Flat 3, 45b Green Road": a house number, up to four words and a street-type word.</summary>
    [GeneratedRegex(@"(?i)(?<![\p{L}\p{N}])\d{1,5}[a-z]?,?[ \t]+(?:[\p{L}'.-]+[ \t]+){0,4}(?:street|st\.|road|rd\.?|avenue|ave\.?|lane|ln\.?|boulevard|blvd\.?|drive|dr\.|way|close|court|ct\.|place|pl\.|square|sq\.|terrace|crescent|gardens|grove|strasse|straße|str\.|rue|calle|via)(?![\p{L}])[^\r\n|;]{0,60}",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex StreetAddress();

    /// <summary>UK-style postcodes ("AB1 2CD", "SW1A 1AA"): numeric postcodes are covered by the long-number rule or are harmless.</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])[A-Z]{1,2}\d[A-Z\d]?[ \t]*\d[A-Z]{2}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Postcode();

    /// <summary>Phone-shaped digit runs libphonenumber could not validate (wrong region, typos): still never sent.</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])\+?\(?\d[\d \-().\/]{6,20}\d(?![\p{L}\p{N}])", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PhoneLike();

    /// <summary>National-ID-like numbers: 9 or more digits in a row.</summary>
    [GeneratedRegex(@"(?<!\d)\d{9,}(?!\d)", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LongNumber();
}
