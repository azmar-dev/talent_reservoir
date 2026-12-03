using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Scoring;

/// <summary>
/// CLAUDE.md rule 4: age, gender, marital status, religion, nationality or ethnicity, photo and health never
/// feed scoring. This catches the common ways those get written into rubric criteria in English, Arabic and
/// Sorani Kurdish. It is a guard rail, not a guarantee: the LLM prompts carry the same rule (Phase 6).
/// <para>
/// Text is normalized first (NFKC; zero-width, bidi, tatweel and Arabic diacritics removed; alef, teh marbuta,
/// yeh and kaf variants folded). Arabic-script words are compared whole after stripping common prefixes
/// (و ف ب ل ك ال), so short terms such as "سن" (age) don't fire inside unrelated words.
/// </para>
/// Words with ordinary job meanings are deliberately left out: "health" (health and safety), "Arabic" or
/// "Kurdish" (languages), "man" (man-hours), "single" (single sign-on), "native" (a language level),
/// "height" (work at height), "دين" (also "debt").
/// </summary>
public static partial class ProtectedAttributes
{
    /// <summary>Arabic-script terms matched as whole words (after prefix stripping).</summary>
    private static readonly string[] ExactWords =
    [
        // Arabic: age, gender, marital status, religion, nationality/ethnicity, appearance, health
        "عمر", "عمره", "عمرها", "سن", "اعمار", "مواليد", "ميلاد", "جنس", "ذكر", "ذكور", "انثى", "اناث", "نساء", "امراه",
        "شاب", "شباب", "شابه", "متزوج", "متزوجه", "اعزب", "عزباء", "مطلق", "مطلقه", "ارمل", "ارمله",
        "متزوجين", "متزوجون", "متزوجات",
        "ديانه", "مسلم", "مسلمه", "مسلمين", "مسلمون", "مسيحي", "مسيحيه", "مسيحيين", "مسيحيون", "سني", "شيعي", "ايزيدي",
        "جنسيه", "قوميه", "عرق", "عرقي", "عرقيه", "عشيره", "طائفه", "محجبه", "حجاب", "اعاقه", "معاق", "وسيم", "وسيمه",
        // Sorani Kurdish: age, gender, religion, nationality, male/female, woman, married, single, disabled
        "تەمەن", "ڕەگەز", "ئایین", "ئاین", "نەتەوە", "نێر", "مێ", "ژن", "ژنان", "خێزاندار", "سەڵت", "کەمئەندام",
    ];

    /// <summary>
    /// Kurdish stems that also match with suffixes (-ی, -ەکە, -ان). Arabic uses exact forms only: an Arabic stem
    /// such as مسلم would also match مسلّمات ("givens").
    /// </summary>
    private static readonly string[] Stems = ["تەمەن", "ڕەگەز", "ئایین", "نەتەوە", "خێزاندار", "کەمئەندام"];

    /// <summary>Multi-word phrases matched anywhere in the normalized text.</summary>
    private static readonly string[] Phrases =
    [
        "الحاله الاجتماعيه", "الحاله الزوجيه", "تاريخ الميلاد", "صوره شخصيه", "الحاله الصحيه", "وێنەی کەسی",
    ];

    private static readonly HashSet<string> ExactSet = new(ExactWords.Select(Normalize), StringComparer.Ordinal);
    private static readonly string[] StemSet = [.. Stems.Select(Normalize)];
    private static readonly (string Normalized, string Shown)[] PhraseSet = [.. Phrases.Select(p => (Normalize(p), p))];
    private static readonly string[] ArabicPrefixes = ["وال", "فال", "بال", "كال", "لل", "ال", "و", "ف", "ب", "ل", "ك"];

    /// <summary>The first protected term found in <paramref name="text"/>, or null.</summary>
    public static string? FindTerm(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var normalized = Normalize(text);

        var m = English().Match(normalized);
        if (m.Success) return m.Value;
        m = NumericAge().Match(normalized);
        if (m.Success) return m.Value;

        foreach (var (phrase, shown) in PhraseSet)
            if (normalized.Contains(phrase, StringComparison.Ordinal)) return shown;

        foreach (Match w in ArabicScriptWord().Matches(normalized))
        {
            foreach (var candidate in WithoutPrefixes(w.Value))
            {
                if (ExactSet.Contains(candidate) || StemSet.Any(s => candidate.StartsWith(s, StringComparison.Ordinal)))
                    return w.Value;
            }
        }
        return null;
    }

    /// <summary>Also checks a criterion's id, written with '_' or '-' between words ("male_only").</summary>
    public static string? FindTermInId(string? id) => id is null ? null : FindTerm(id.Replace('_', ' ').Replace('-', ' '));

    private static IEnumerable<string> WithoutPrefixes(string word)
    {
        yield return word;
        foreach (var p in ArabicPrefixes)
            if (word.Length > p.Length + 1 && word.StartsWith(p, StringComparison.Ordinal))
                yield return word[p.Length..];
    }

    /// <summary>NFKC, invisible and diacritic marks removed, Arabic letter variants folded.</summary>
    public static string Normalize(string text)
    {
        var s = text.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case 'ـ' or '­' or '؜' or '﻿' or 'ٰ' or (>= 'ً' and <= 'ٟ')
                    or (>= '​' and <= '‏') or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩'):
                    break; // tatweel, soft hyphen, diacritics (tashkeel), zero-width and bidi marks
                case 'أ' or 'إ' or 'آ' or 'ٱ': sb.Append('ا'); break;
                case 'ة': sb.Append('ه'); break;
                case 'ى' or 'ی': sb.Append('ي'); break;
                case 'ک': sb.Append('ك'); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    // Arabic-script letters (Arabic, Persian and Kurdish), excluding digits and punctuation.
    [GeneratedRegex(@"[ؠ-يٮ-ۓەۮۯۺ-ۿ]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex ArabicScriptWord();

    [GeneratedRegex(
        @"\b(age|aged|ages|years? old|young|younger|older|date of birth|birth ?date|born|dob|" +
        @"gender|male|males|female|females|woman|women|men|ladies|lady|girls?|boys?|gentlemen|sex|" +
        @"marital|married|unmarried|spouse|wife|husband|divorced|widowed|" +
        @"religion|religious|muslim|christian|jewish|hindu|buddhist|yazidi|sunni|shia|shiite|catholic|hijab|veiled|" +
        @"nationality|nationalities|nationals|citizen|citizens|citizenship|ethnic|ethnicity|race|racial|tribe|tribal|" +
        @"photo|photos|photograph|picture|headshot|good[- ]looking|attractive|appearance|" +
        @"disability|disabled|handicap|handicapped|pregnant|pregnancy|medical condition|health condition|healthy|smoker|non-smoker)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex English();

    /// <summary>"under 30", "not older than 35", "max 40" — but not "minimum 10 years of experience".</summary>
    [GeneratedRegex(
        @"\b(under|below|over|above|max(imum)?|not (older|more) than|younger than|less than)\s+[1-9][0-9]\b(?!\s*\+?\s*(years?|yrs?)\s+(of\s+)?(experience|exp|in|as|working))(?!\s*(%|percent|kg|km|hours?|days?|months?|people|staff|employees|projects|sites))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex NumericAge();
}
