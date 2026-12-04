using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Candidates;

/// <summary>
/// The candidate's name without an LLM (doc 04 §3.4): the first short line near the top that looks like a person's
/// name. Used for the candidate record with TrainingAllowed providers, and to replace the name with [CANDIDATE] in
/// what such providers receive.
/// </summary>
public static partial class NameHeuristic
{
    private static readonly HashSet<string> Headers = new(StringComparer.OrdinalIgnoreCase)
    {
        "curriculum vitae", "resume", "résumé", "cv", "profile", "personal details", "personal information", "contact", "summary",
        "cover letter", "dear hiring manager", "professional summary", "career objective", "objective",
        "السيرة الذاتية", "سيرة ذاتية", "المعلومات الشخصية", "ژیاننامە", "ژیاننامه", "زانیاری کەسی",
    };

    /// <summary>A line with one of these words is a job title, not a name ("Software Engineer", "Chief Accountant").</summary>
    private static readonly HashSet<string> RoleWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "engineer", "manager", "accountant", "developer", "officer", "specialist", "analyst", "consultant", "assistant", "director",
        "technician", "teacher", "nurse", "designer", "architect", "administrator", "coordinator", "supervisor", "executive", "intern",
        "lead", "head", "chief", "senior", "junior", "clerk", "operator", "agent", "representative", "auditor", "lawyer", "doctor",
        "pharmacist", "driver", "secretary", "receptionist", "recruiter", "programmer", "scientist", "researcher", "lecturer", "professor",
        "electrician", "mechanic", "foreman", "surveyor", "planner", "buyer", "cashier", "trainer", "translator", "writer", "editor",
    };

    public static string? Guess(string text)
    {
        foreach (var raw in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(6))
        {
            var line = raw.Trim('|', '-', '•', ':', ' ');
            if (line.Length is < 4 or > 60 || Headers.Contains(line)) continue;
            if (!NameShape().IsMatch(line) && !UncasedName().IsMatch(line)) continue;
            if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => RoleWords.Contains(w.Trim('.', ',')))) continue;
            return line;
        }
        return null;
    }

    /// <summary>
    /// Name words from email local parts ("jane.doe" → "Jane Doe"), for redaction when the first lines give no name.
    /// Words under 3 letters and generic boxes (info, jobs, cv...) are skipped.
    /// </summary>
    public static string? FromEmails(IEnumerable<string> emails)
    {
        var words = emails.Select(e => e.Split('@')[0])
            .SelectMany(local => local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries))
            .Select(w => new string(w.Where(char.IsLetter).ToArray()))
            .Where(w => w.Length >= 3 && !GenericLocalParts.Contains(w))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToList();
        return words.Count == 0 ? null : string.Join(' ', words);
    }

    private static readonly HashSet<string> GenericLocalParts = new(StringComparer.OrdinalIgnoreCase)
    {
        "info", "jobs", "job", "career", "careers", "contact", "mail", "email", "admin", "office", "resume", "work", "apply", "hello",
    };

    /// <summary>Replaces the name and each of its words (3+ letters) with [CANDIDATE], whole words, any case.</summary>
    public static string Redact(string text, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return text;
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim('.', ',', '(', ')'))
            .Where(p => p.Length >= 3 || (p.Length >= 2 && p.All(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.OtherLetter)))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(p => p.Length).Select(Regex.Escape).ToList();
        if (parts.Count == 0) return text;
        var pattern = new Regex(@"(?<![\p{L}\p{Mn}])(?:" + string.Join('|', parts) + @")(?![\p{L}\p{Mn}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return pattern.Replace(text, "[CANDIDATE]");
    }

    /// <summary>2–4 words in a script without letter case (Arabic, Sorani...), where capitals cannot mark a name.</summary>
    [GeneratedRegex(@"^[\p{Lo}\p{Mn}\u200C\u200D]+(?:\s+[\p{Lo}\p{Mn}\u200C\u200D]+){1,3}$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex UncasedName();

    /// <summary>2–4 words of letters (apostrophes, hyphens, initials allowed), each capitalised or all caps.</summary>
    [GeneratedRegex(@"^(?:\p{Lu}[\p{L}'’-]*\.?|\p{Lu}\.)(?:\s+(?:\p{Lu}[\p{L}'’-]*\.?|\p{Lu}\.|(?:de|van|von|al|el|bin|da|di|la|le)\b)){1,3}$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex NameShape();
}
