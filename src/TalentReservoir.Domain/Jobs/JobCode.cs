using System.Globalization;
using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Jobs;

/// <summary>
/// Human-facing job codes, <c>{PREFIX}-{YYYY}-{seq:4}-{check}</c> (doc 02 §Job code). The check character is
/// Luhn mod 36 over <c>YYYY</c> + <c>seq</c> zero-padded to at least 4 digits, so <c>JOB-2026-42</c> and
/// <c>JOB-2026-0042</c> name the same job.
/// </summary>
public static partial class JobCode
{
    public const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    public const int MaxSeq = 999_999;
    public const int MinYear = 2000;
    public const int MaxYear = 2099;

    public static string Payload(int year, int seq) =>
        year.ToString("D4", CultureInfo.InvariantCulture) + seq.ToString("D4", CultureInfo.InvariantCulture);

    public static string Format(string prefix, int year, int seq)
    {
        if (!Prefix().IsMatch(prefix)) throw new ArgumentException("The prefix must be 2-6 capital letters.", nameof(prefix));
        if (year is < MinYear or > MaxYear) throw new ArgumentOutOfRangeException(nameof(year));
        if (seq is < 1 or > MaxSeq) throw new ArgumentOutOfRangeException(nameof(seq));
        return $"{prefix}-{year:D4}-{seq.ToString("D4", CultureInfo.InvariantCulture)}-{CheckCharacter(year, seq)}";
    }

    public static char CheckCharacter(int year, int seq) => LuhnMod36.Generate(Payload(year, seq));

    public static bool IsValidCheck(int year, int seq, char check) =>
        Alphabet.Contains(char.ToUpperInvariant(check), StringComparison.Ordinal) && CheckCharacter(year, seq) == char.ToUpperInvariant(check);

    [GeneratedRegex(@"^[A-Z]{2,6}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex Prefix();
}

/// <summary>Luhn mod N for N = 36 over the alphabet 0-9A-Z (catches every single-character error and most transpositions).</summary>
public static class LuhnMod36
{
    private const int N = 36;

    private static int CodePoint(char c)
    {
        var i = JobCode.Alphabet.IndexOf(char.ToUpperInvariant(c), StringComparison.Ordinal);
        return i >= 0 ? i : throw new ArgumentException($"'{c}' is not in the code alphabet.", nameof(c));
    }

    public static char Generate(string input)
    {
        var factor = 2;
        var sum = 0;
        for (var i = input.Length - 1; i >= 0; i--)
        {
            var addend = factor * CodePoint(input[i]);
            factor = factor == 2 ? 1 : 2;
            sum += addend / N + addend % N;
        }
        return JobCode.Alphabet[(N - sum % N) % N];
    }

    public static bool Validate(string inputWithCheck)
    {
        var factor = 1;
        var sum = 0;
        for (var i = inputWithCheck.Length - 1; i >= 0; i--)
        {
            var addend = factor * CodePoint(inputWithCheck[i]);
            factor = factor == 2 ? 1 : 2;
            sum += addend / N + addend % N;
        }
        return sum % N == 0;
    }
}
