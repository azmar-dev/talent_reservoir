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

    /// <summary>Words that are never part of a person's name: organizations, documents, topics ("… LLC", "… Safety Culture").</summary>
    private static readonly HashSet<string> NotNameWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "of", "the", "and", "for", "in", "on", "to", "llc", "ltd", "inc", "co", "company", "group", "services", "engineering", "corporation",
        "international", "trading", "contracting", "construction", "petroleum", "oil", "gas", "development", "culture", "safety", "hse",
        "machine", "tower", "project", "report", "training", "course", "certificate", "calibration", "university", "college", "school",
        "institute", "ministry", "department", "hospital", "bank", "hotel", "center", "centre", "academy", "foundation", "organization",
        "curriculum", "vitae", "resume", "cv", "profile", "personal", "details", "information", "contact", "summary", "objective",
        "education", "experience", "skills", "languages", "references", "address", "phone", "email", "mobile", "dear", "whom",
    };

    /// <summary>"Name:", "Full name:", "Employee name -", "الاسم:", "ناوی تەواو:" … followed by the name, or by nothing (the name is on the next line).</summary>
    [GeneratedRegex(@"^\s*(?:full\s*name|employee\s*name|candidate\s*name|applicant\s*name|first\s*name|name\s*(?:and|&)\s*surname|name|الاسم(?:\s*(?:الكامل|الثلاثي|الرباعي))?|اسم\s*(?:الموظف|المتقدم)|ناو(?:ی\s*(?:تەواو|سیانی|چواری|کەسی))?)\s*[:：\-–]\s*(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex Labelled();

    [GeneratedRegex(@"^(?:(?:mr|mrs|ms|miss|dr|eng|engr)\.?\s+|(?:المهندس|المهندسة|الدكتور|الدكتورة|د\.)\s*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex Title();

    /// <summary>"Jane Doe | Accountant", "JANE DOE – Erbil", "Jane Doe, MBA": the name is the first part.</summary>
    [GeneratedRegex(@"\s[|–—•·]\s|\s-\s|,|\s{3,}|\t", RegexOptions.CultureInvariant, 250)]
    private static partial Regex Separator();

    [GeneratedRegex(@"^(?:curriculum\s+vitae|resume|résumé|cv|السيرة\s+الذاتية)\s*(?:of|[:\-–])?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CvPrefix();

    /// <summary>
    /// The person's name from the CV text: a labelled line ("Full name: …") in the first 40 lines, else the first line
    /// of the first 10 that looks like a name (2–5 words; the part before a separator; titles like "Eng." left out).
    /// </summary>
    public static string? Guess(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(40).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (Labelled().Match(lines[i]) is not { Success: true } m) continue;
            var value = m.Groups[1].Value.Trim();
            if (value.Length == 0 && i + 1 < lines.Count) value = lines[i + 1];
            if (Accept(Separator().Split(value)[0]) is { } labelled) return labelled;
        }
        foreach (var line in lines.Take(10))
        {
            if (Headers.Contains(line.Trim('|', '-', '•', ':', ' '))) continue;
            if (Accept(CvPrefix().Replace(Separator().Split(line)[0].Trim(), "")) is { } name) return name;
        }
        return null;
    }

    /// <summary>The value if it looks like a person's name (e.g. an email sender's display name), else null.</summary>
    public static string? AsName(string? value) => string.IsNullOrWhiteSpace(value) ? null : Accept(value.Trim().Trim('"', '\''));

    private static string? Accept(string candidate)
    {
        var line = Title().Replace(candidate.Trim().Trim('|', '-', '•', ':', '·', '*', '_', '=', '–', '—', ' ', '\t'), "").Trim();
        if (line.Length is < 4 or > 70 || Headers.Contains(line)) return null;
        if (!NameShape().IsMatch(line) && !UncasedName().IsMatch(line)) return null;
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('.', ','));
        return words.Any(w => RoleWords.Contains(w) || NotNameWords.Contains(w)) ? null : line;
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

    /// <summary>2–5 words in a script without letter case (Arabic, Sorani...), where capitals cannot mark a name.</summary>
    [GeneratedRegex(@"^[\p{Lo}\p{Mn}\u200C\u200D]+(?:\s+[\p{Lo}\p{Mn}\u200C\u200D]+){1,4}$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex UncasedName();

    /// <summary>2–5 words of letters (apostrophes, hyphens, initials allowed), each capitalised or all caps.</summary>
    [GeneratedRegex(@"^(?:\p{Lu}[\p{L}'’-]*\.?|\p{Lu}\.)(?:\s+(?:\p{Lu}[\p{L}'’-]*\.?|\p{Lu}\.|(?:de|van|von|al|el|bin|da|di|la|le|abu|abdul)\b)){1,4}$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex NameShape();
}
