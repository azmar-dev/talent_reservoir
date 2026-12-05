using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Backlog;

/// <summary>
/// A subject reduced to the words that name a role (doc 03 §7): reply and forward prefixes, e-mail addresses, links,
/// numbers, dates, the sender's name and application boilerplate ("CV", "application for the … position") removed,
/// lower case, plural "s" dropped. "RE: Application for the Accountant position – Dana Field" and
/// "accountants vacancy" both become "accountant". Similar keys are clustered; a key is also a legacy alias.
/// </summary>
public static partial class SubjectKey
{
    public const int MaxLength = 200;

    /// <summary>Words that say "this is an application", not which job it is for (several languages, kept short).</summary>
    private static readonly HashSet<string> Boilerplate = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "for", "of", "to", "in", "at", "as", "on", "and", "or", "with", "from", "by", "my", "i", "am", "me", "your", "our",
        "re", "fw", "fwd", "aw", "wg", "sv", "tr", "rv", "antw", "ref", "reference", "regarding", "subject", "no",
        "application", "applications", "apply", "applying", "applied", "applicant", "candidate", "candidacy", "submission", "submitted",
        "cv", "cvs", "resume", "resumes", "résumé", "curriculum", "vitae", "vita", "cover", "letter", "attached", "attachment", "please", "find",
        "post", "position", "positions", "vacancy", "vacancies", "job", "jobs", "role", "opening", "openings", "opportunity", "career", "careers",
        "hiring", "recruitment", "interest", "interested", "dear", "sir", "madam", "hr", "team", "hello", "hi", "new", "request",
        "طلب", "وظيفة", "سيرة", "ذاتية", "تقديم", "على", "الى", "إلى", "من", "في",
    };

    /// <param name="names">Words of the sender's or candidate's name, removed so they never become part of a key.</param>
    public static string From(string? subject, params string?[] names)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "";
        var text = subject.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        text = Prefixes().Replace(text, "");
        text = Emails().Replace(text, " ");
        text = Links().Replace(text, " ");
        var drop = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            if (!string.IsNullOrWhiteSpace(name))
                foreach (var w in Words(name.Normalize(NormalizationForm.FormKC).ToLowerInvariant()))
                    if (w.Length >= 2) drop.Add(w);

        var kept = new List<string>();
        foreach (var raw in Words(text))
        {
            if (raw.Length < 2 || Boilerplate.Contains(raw) || drop.Contains(raw)) continue;
            var w = Singular(raw);
            if (Boilerplate.Contains(w) || kept.Contains(w)) continue;
            kept.Add(w);
        }
        var key = string.Join(' ', kept);
        return key.Length <= MaxLength ? key : key[..MaxLength].TrimEnd();
    }

    /// <summary>Letters only: digits (dates, phone numbers, reference numbers) and punctuation split words and vanish.</summary>
    private static IEnumerable<string> Words(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsLetter(c) || (sb.Length > 0 && char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark))
                sb.Append(c);
            else if (sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private static string Singular(string w) =>
        w.Length > 4 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) && !w.EndsWith("us", StringComparison.Ordinal) && !w.EndsWith("is", StringComparison.Ordinal)
            ? w[..^1] : w;

    /// <summary>
    /// How alike two keys are, 0–1: the larger of word overlap (Jaccard) and character-trigram overlap (Dice), so
    /// "accountant" and "acountant" (a typo) match, while "civil engineer" and "software engineer" stay apart.
    /// </summary>
    public static double Similarity(string a, string b) => Similarity(new KeyProfile(a), new KeyProfile(b));

    /// <summary>A key with its words and trigrams computed once, for comparing it with many others.</summary>
    public sealed class KeyProfile(string key)
    {
        public string Key { get; } = key;
        public HashSet<string> Words { get; } = key.Length == 0 ? [] : [.. key.Split(' ')];
        public Dictionary<string, int> Grams { get; } = key.Length == 0 ? [] : Trigrams(key);
        public int GramCount => Grams.Values.Sum();
    }

    public static double Similarity(KeyProfile a, KeyProfile b)
    {
        if (a.Key.Length == 0 || b.Key.Length == 0) return 0;
        if (string.Equals(a.Key, b.Key, StringComparison.Ordinal)) return 1;
        var common = a.Words.Count(b.Words.Contains);
        var jaccard = (double)common / (a.Words.Count + b.Words.Count - common);
        var shared = 0;
        foreach (var (g, n) in a.Grams)
            if (b.Grams.TryGetValue(g, out var m)) shared += Math.Min(n, m);
        var dice = 2.0 * shared / (a.GramCount + b.GramCount);
        return Math.Max(jaccard, dice);
    }

    private static Dictionary<string, int> Trigrams(string key)
    {
        var grams = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var word in key.Split(' '))
        {
            var padded = "  " + word + " ";
            for (var i = 0; i + 3 <= padded.Length; i++)
            {
                var g = padded.Substring(i, 3);
                grams[g] = grams.GetValueOrDefault(g) + 1;
            }
        }
        return grams;
    }

    [GeneratedRegex(@"^(\s*((re|fw|fwd|aw|wg|sv|vs|tr|rv|antw|r|f)\s*(\[\d+\])?\s*[:：]\s*)|\s*\[[^\]]{0,40}\]\s*)+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Prefixes();

    [GeneratedRegex(@"[^\s<>()\[\]]+@[^\s<>()\[\]]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Emails();

    [GeneratedRegex(@"(https?://|www\.)\S+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Links();
}
