using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Scoring;

/// <summary>
/// CLAUDE.md rule 4: age, gender, marital status, religion, nationality or ethnicity, photo and health never
/// feed scoring. This catches the common ways those get written into rubric criteria (English and Arabic).
/// It is a guard rail, not a guarantee: the LLM prompts carry the same rule.
/// Words with ordinary job meanings are deliberately left out: "health" (health and safety), "Arabic" or
/// "Kurdish" (languages), "man" (man-hours), "single" (single sign-on), "native" (a language level).
/// </summary>
public static partial class ProtectedAttributes
{
    private static readonly string[] ArabicTerms =
    [
        "العمر", "عمره", "مواليد", "تاريخ الميلاد", "الجنس", "ذكور", "إناث", "أنثى", "نساء",
        "متزوج", "أعزب", "عزباء", "الحالة الاجتماعية", "الحالة الزوجية", "الديانة", "مسلم", "مسيحي",
        "الجنسية", "القومية", "عرقي", "العشيرة", "صورة شخصية", "الحالة الصحية", "إعاقة",
    ];

    // Longest first, so the message names the most precise term ("الجنسية", not its prefix "الجنس").
    private static readonly string[] ArabicByLength = [.. ArabicTerms.OrderByDescending(t => t.Length)];

    /// <summary>The first protected term found in <paramref name="text"/>, or null.</summary>
    public static string? FindTerm(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = English().Match(text);
        if (m.Success) return m.Value;
        return ArabicByLength.FirstOrDefault(t => text.Contains(t, StringComparison.Ordinal));
    }

    [GeneratedRegex(
        @"\b(age|aged|ages|years? old|young|younger|older|date of birth|birth ?date|born|dob|" +
        @"gender|male|males|female|females|woman|women|sex|" +
        @"marital|married|unmarried|spouse|wife|husband|" +
        @"religion|religious|muslim|christian|jewish|hindu|buddhist|yazidi|sunni|shia|shiite|catholic|" +
        @"nationality|nationalities|nationals|citizen|citizens|citizenship|ethnic|ethnicity|race|racial|tribe|tribal|" +
        @"photo|photos|photograph|picture|headshot|good[- ]looking|attractive|appearance|" +
        @"disability|disabled|handicap|handicapped|pregnant|pregnancy|medical condition|health condition|healthy)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex English();
}
