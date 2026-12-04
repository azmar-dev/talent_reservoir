using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Candidates;

/// <summary>A contact detail found in CV text, with its position (for redaction) and normalized value (for matching).</summary>
public sealed record FoundContact(IdentifierKind Kind, string Normalized, int Start, int Length);

/// <summary>
/// Finds emails, LinkedIn and GitHub profile links, and any other URL, in extracted CV text (doc 04 §3). Phone numbers
/// need libphonenumber and are found in Infrastructure. Pure text work on the extractor's output, never on a file.
/// With <c>strict</c> (redaction) a regex timeout propagates, so a partial scan never lets text through (fail closed);
/// identity matching keeps what was found.
/// </summary>
public static partial class ContactScanner
{
    public const int MaxInput = 1_000_000;

    /// <summary>"x.NET" and similar skill names that look like host names.</summary>
    private static readonly HashSet<string> NotHosts = new(StringComparer.OrdinalIgnoreCase)
        { "asp.net", "vb.net", "ado.net", "dot.net", "f.net" };

    public static IReadOnlyList<FoundContact> Emails(string text, bool strict = false) =>
        Scan(text, EmailPattern(), strict, m => IdentityNormalizer.Email(m.Value) is { } v ? new FoundContact(IdentifierKind.Email, v, m.Index, m.Length) : null);

    /// <summary>Spaced or spelled-out addresses ("jane @ mail.com", "jane (at) mail (dot) com"): redacted, never matched.</summary>
    public static IReadOnlyList<(int Start, int Length)> ObfuscatedEmails(string text) =>
        Scan(text, ObfuscatedEmailPattern(), strict: true, m => new FoundContact(IdentifierKind.Email, "", m.Index, m.Length))
            .Select(c => (c.Start, c.Length)).ToList();

    public static IReadOnlyList<FoundContact> Profiles(string text, bool strict = false) =>
        Scan(text, UrlPattern(), strict, m =>
            IdentityNormalizer.LinkedIn(m.Value) is { } li ? new FoundContact(IdentifierKind.LinkedIn, li, m.Index, m.Length)
            : IdentityNormalizer.Github(m.Value) is { } gh ? new FoundContact(IdentifierKind.Github, gh, m.Index, m.Length)
            : null);

    /// <summary>Every URL-like span (for redaction: URLs never go to an LLM, doc 04 §3). Throws on a regex timeout.</summary>
    public static IReadOnlyList<(int Start, int Length, string Host)> Urls(string text)
    {
        var found = new List<(int, int, string)>();
        foreach (Match m in UrlPattern().Matches(Cut(text)))
        {
            var host = m.Groups["host"].Value.ToLowerInvariant();
            if (NotHosts.Contains(host)) continue;
            found.Add((m.Index, m.Length, host));
        }
        return found;
    }

    private static List<FoundContact> Scan(string text, Regex pattern, bool strict, Func<Match, FoundContact?> map)
    {
        var found = new List<FoundContact>();
        try
        {
            foreach (Match m in pattern.Matches(Cut(text)))
                if (map(m) is { } c) found.Add(c);
        }
        catch (RegexMatchTimeoutException) when (!strict)
        {
            // identity matching on pathological text: keep what was found
        }
        return found;
    }

    private static string Cut(string text) => text.Length <= MaxInput ? text : text[..MaxInput];

    [GeneratedRegex(@"(?<![\p{L}\p{N}._%+-])[\p{L}\p{N}._%+-]{1,64}@(?:[\p{L}\p{N}-]{1,63}\.)+[\p{L}]{2,24}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}._%+-])[\p{L}\p{N}._%+-]{1,64}[ \t]*(?:@|\(at\)|\[at\]|\{at\})[ \t]*[\p{L}\p{N}-]{1,63}(?:[ \t]*(?:\.|\(dot\)|\[dot\]|\{dot\})[ \t]*[\p{L}\p{N}-]{1,63}){1,4}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ObfuscatedEmailPattern();

    /// <summary>
    /// A scheme or "www." (to the next space); a host with a common generic TLD; any host with a path; or a host with a
    /// country TLD and at least two labels (example.co.uk). Starts only at the beginning of a label run (linear time).
    /// Bare "Node.js" or "B.Sc" are not hosts.
    /// </summary>
    [GeneratedRegex(@"(?:https?://|www\.)(?<host>[^\s/<>""')\]]{1,253})[^\s<>""')\]]*"
                    + @"|(?<![\p{L}\p{N}.@-])(?<host>(?:[a-z0-9-]{1,63}\.)+(?:com|net|org|io|dev|me|info|biz|ai|app|xyz|online|site|tech|page|cloud|studio|design|blog|link|website|portfolio)|(?:[a-z0-9-]{1,63}\.){2,}[a-z]{2})(?![\p{L}\p{N}-])(?:/[^\s<>""')\]]*)?"
                    + @"|(?<![\p{L}\p{N}.@-])(?<host>(?:[a-z0-9-]{1,63}\.)+[a-z]{2,24})/[^\s<>""')\]]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UrlPattern();
}
