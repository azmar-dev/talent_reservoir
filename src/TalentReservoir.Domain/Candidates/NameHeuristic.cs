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
        "name", "names", "surname", "full", "fullname", "firstname", "lastname",
        "work", "history", "experience", "education", "skills", "languages", "references", "employment", "career", "qualifications",
        "projects", "achievements", "hobbies", "interests", "computer", "declaration", "personal", "academic", "professional",
        "region", "city", "street", "district", "province", "governorate", "country", "road", "quarter", "neighborhood", "village", "town",
        "of", "the", "and", "for", "in", "on", "to", "llc", "ltd", "inc", "co", "company", "group", "services", "engineering", "corporation",
        "international", "trading", "contracting", "construction", "petroleum", "oil", "gas", "development", "culture", "safety", "hse",
        "machine", "tower", "project", "report", "training", "course", "certificate", "calibration", "university", "college", "school",
        "institute", "ministry", "department", "hospital", "bank", "hotel", "center", "centre", "academy", "foundation", "organization",
        "curriculum", "vitae", "resume", "cv", "profile", "personal", "details", "information", "contact", "summary", "objective",
        "education", "experience", "skills", "languages", "references", "address", "phone", "email", "mobile", "dear", "whom",
    };

    /// <summary>
    /// "Name:", "Full name:", "Employee name -", "الاسم:", "ناوی تەواو:" … followed by the name, or by nothing (the name
    /// is on the next line, often as ": Jane Doe" in two-column tables). A label alone on its line needs no colon.
    /// </summary>
    [GeneratedRegex(@"^\s*(?:full\s*name|employee\s*name|candidate\s*name|applicant\s*name|first\s*name|name\s*(?:and|&)\s*surname|name|الاسم(?:\s*(?:الكامل|الثلاثي|الرباعي))?|اسم\s*(?:الموظف|المتقدم)|ناو(?:ی\s*(?:تەواو|سیانی|چواری|کەسی))?)\s*(?:[:：\-–]\s*(.*)|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex Labelled();

    /// <summary>"Surname: Doe", "Last name: Doe", "اللقب: …", "نازناو: …" (value on the line or the next one).</summary>
    [GeneratedRegex(@"^\s*(?:surname|last\s*name|family\s*name|اللقب|اسم\s*العائلة|نازناو|ناوی\s*خێزان)\s*(?:[:：\-–]\s*(.*)|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex SurnameLabel();

    private static string ValueAfter(Match m, List<string> lines, int i)
    {
        var value = m.Groups[1].Value.Trim();
        if (value.Length == 0 && i + 1 < lines.Count && !Labelled().IsMatch(lines[i + 1])) value = lines[i + 1];
        return value.TrimStart(':', '：', '-', '–', ' ', '\t').Trim();
    }

    [GeneratedRegex(@"^(?:(?:mr|mrs|ms|miss|dr|eng|engr)\.?\s+|(?:المهندس|المهندسة|الدكتور|الدكتورة|د\.)\s*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex Title();

    /// <summary>"Jane Doe | Accountant", "JANE DOE – Erbil", "Jane Doe, MBA": the name is the first part.</summary>
    [GeneratedRegex(@"\s[|–—•·]\s|\s-\s|,|\s{3,}|\t", RegexOptions.CultureInvariant, 250)]
    private static partial Regex Separator();

    [GeneratedRegex(@"^(?:curriculum\s+vitae|resume|résumé|cv|السيرة\s+الذاتية)\s*(?:of|[:\-–])?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CvPrefix();

    /// <summary>
    /// The person's name from the CV text, in this order:
    /// <list type="number">
    /// <item>a labelled line ("Full name: …") in the first 40 lines;</item>
    /// <item>a short line in the first 80 that shares a word with the CV's own email address ("ALEX MORGAN" with
    /// alex.morgan99@…), in any case: design CVs put the name in a banner that text extraction reads out mid-page, and
    /// OCR often gets the case of a surname wrong;</item>
    /// <item>the first line of the first 10 that looks like a name (2–5 words; the part before a separator; titles
    /// like "Eng." left out).</item>
    /// </list>
    /// </summary>
    public static string? Guess(string text) => Guesses(text).FirstOrDefault();

    /// <summary>
    /// <see cref="Guess"/>, but a name rule that runs too long gives no name instead of an error: for naming a
    /// candidate. Never for redaction, which must fail closed.
    /// </summary>
    public static string? TryGuess(string text)
    {
        try { return Guess(text); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>
    /// Every name each rule finds, best first: for redaction before an AI provider that may train on data, so a wrong
    /// pick by one rule never leaves the real name in the text (review M1). Throws on a regex timeout (fail closed).
    /// </summary>
    public static IReadOnlyList<string> AllGuesses(string text) => [.. Guesses(text).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static IEnumerable<string> Guesses(string text)
    {
        var all = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(80).ToList();
        var lines = all.Take(40).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (Labelled().Match(lines[i]) is not { Success: true } m) continue;
            if (Accept(Separator().Split(ValueAfter(m, lines, i))[0]) is not { } labelled) continue;
            // A "Surname" row just below completes a first-names-only "Full name" row.
            for (var j = i + 1; j < Math.Min(i + 4, lines.Count); j++)
            {
                if (SurnameLabel().Match(lines[j]) is not { Success: true } s) continue;
                if (Accept(labelled + " " + ValueAfter(s, lines, j)) is { } whole
                    && !labelled.Contains(ValueAfter(s, lines, j), StringComparison.OrdinalIgnoreCase)) labelled = whole;
                break;
            }
            yield return labelled;
            break;
        }
        if (EmailBacked(text, all) is { } backed) yield return backed;
        foreach (var line in lines.Take(10))
        {
            if (Headers.Contains(line.Trim('|', '-', '•', ':', ' '))) continue;
            if (Accept(CvPrefix().Replace(Separator().Split(line)[0].Trim(), "")) is { } name) { yield return name; break; }
        }
    }

    private static string? EmailBacked(string text, List<string> lines)
    {
        // Whole parts of the address ("ari.nawzad.1990" → ari, nawzad), not any fragment: "dan" is inside many addresses.
        var locals = ContactScanner.Emails(text).Select(e => e.Normalized.Split('@')[0].ToLowerInvariant()).ToList();
        var tokens = locals.SelectMany(l => NonLetters().Split(l)).Where(t => t.Length >= 3 && !GenericLocalParts.Contains(t)).ToHashSet();
        if (tokens.Count == 0) return null;
        // An address written as one run ("shilanomer") may start or end with a name word of 4+ letters.
        bool InEmail(string w) => tokens.Contains(w)
            || (w.Length >= 4 && tokens.Any(t => t.Length > w.Length && (t.StartsWith(w, StringComparison.Ordinal) || t.EndsWith(w, StringComparison.Ordinal))));
        foreach (var raw in lines)
        {
            var line = Title().Replace(CvPrefix().Replace(Separator().Split(raw)[0].Trim(), "").Trim('|', '-', '•', ':', '·', '*', '_', '=', '–', '—', ' ', '\t'), "").Trim();
            if (line.Length is < 4 or > 70 || Headers.Contains(line) || !LooseName().IsMatch(line)) continue;
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Any(w => RoleWords.Contains(w) || NotNameWords.Contains(w) || Headers.Contains(w))) continue;
            if (!words.Any(w => w.Length >= 3 && InEmail(w.ToLowerInvariant()))) continue;
            // OCR lower-cased words get their capital back; ALL-CAPS and mixed names stay as written.
            return string.Join(' ', words.Select(w => w.All(char.IsLower) ? char.ToUpperInvariant(w[0]) + w[1..] : w));
        }
        return null;
    }

    [GeneratedRegex(@"[^\p{L}]+", RegexOptions.CultureInvariant, 250)]
    private static partial Regex NonLetters();

    /// <summary>2–5 words of letters (any case or script), apostrophes and hyphens: no digits, no punctuation.</summary>
    [GeneratedRegex(@"^[\p{L}\p{Mn}'’-]{2,}(?:\s+[\p{L}\p{Mn}'’-]{2,}){1,4}$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex LooseName();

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
