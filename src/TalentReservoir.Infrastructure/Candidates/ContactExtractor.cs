using PhoneNumbers;
using TalentReservoir.Domain.Candidates;

namespace TalentReservoir.Infrastructure.Candidates;

/// <summary>
/// Deterministic contact extraction from CV text (doc 04 §3: contacts never come from, or go to, an LLM).
/// Phones are normalized to E.164 with libphonenumber, using the org's default region for national numbers.
/// </summary>
public static class ContactExtractor
{
    /// <summary>
    /// Identity matching looks at the top of the CV only, and at most two values per kind: referees' contact details
    /// usually come at the end, and an identifier taken from someone else would wrongly merge two people (ADR 0011).
    /// </summary>
    public const int IdentityWindow = 2500;
    public const int MaxPerKind = 2;

    private static readonly PhoneNumberUtil Phones = PhoneNumberUtil.GetInstance();

    /// <summary>The candidate's own identifiers, strongest kind first.</summary>
    public static IReadOnlyList<FoundContact> Identities(string text, string? defaultRegion)
    {
        var top = text.Length <= IdentityWindow ? text : text[..IdentityWindow];
        return ContactScanner.Emails(top).Concat(ContactScanner.Profiles(top)).Concat(FindPhones(top, defaultRegion))
            .DistinctBy(c => (c.Kind, c.Normalized))
            .GroupBy(c => c.Kind)
            .SelectMany(g => g.OrderBy(c => c.Start).Take(MaxPerKind))
            .OrderBy(c => Strength(c.Kind)).ThenBy(c => c.Start)
            .ToList();
    }

    /// <summary>Every phone number in the text. With <paramref name="strict"/> (redaction) a parser failure throws (fail closed).</summary>
    public static IReadOnlyList<FoundContact> FindPhones(string text, string? defaultRegion, bool strict = false)
    {
        var found = new List<FoundContact>();
        var region = string.IsNullOrEmpty(defaultRegion) ? "ZZ" : defaultRegion; // ZZ: only numbers written with +country
        var input = text.Length <= ContactScanner.MaxInput ? text : text[..ContactScanner.MaxInput];
        try
        {
            foreach (var match in Phones.FindNumbers(input, region, PhoneNumberUtil.Leniency.VALID, long.MaxValue))
            {
                var e164 = Phones.Format(match.Number, PhoneNumberFormat.E164);
                found.Add(new FoundContact(IdentifierKind.Phone, e164, match.Start, match.Length));
            }
        }
        catch (Exception e) when (!strict && e is NumberParseException or ArgumentException)
        {
            // unparseable text: no phones
        }
        return found;
    }

    /// <summary>How much a match on this kind is trusted when identifiers disagree.</summary>
    public static int Strength(IdentifierKind kind) => kind switch
    {
        IdentifierKind.Email => 0,
        IdentifierKind.LinkedIn => 1,
        IdentifierKind.Phone => 2,
        _ => 3,
    };
}
