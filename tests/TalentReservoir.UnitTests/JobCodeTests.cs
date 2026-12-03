using TalentReservoir.Domain.Jobs;

namespace TalentReservoir.UnitTests;

public sealed class JobCodeTests
{
    // Reference values computed with an independent Luhn mod 36 implementation.
    [Theory]
    [InlineData(2026, 42, "JOB-2026-0042-C")]
    [InlineData(2026, 1, "JOB-2026-0001-I")]
    [InlineData(2026, 7, "JOB-2026-0007-6")]
    [InlineData(2025, 123, "JOB-2025-0123-C")]
    [InlineData(2026, 9999, "JOB-2026-9999-2")]
    [InlineData(2026, 12345, "JOB-2026-12345-Y")]
    [InlineData(2027, 1, "JOB-2027-0001-G")]
    public void Format_pads_the_sequence_and_appends_the_luhn_mod_36_check(int year, int seq, string expected)
    {
        Assert.Equal(expected, JobCode.Format("JOB", year, seq));
        Assert.True(JobCode.IsValidCheck(year, seq, expected[^1]));
        Assert.True(JobCode.IsValidCheck(year, seq, char.ToLowerInvariant(expected[^1])));
        Assert.True(LuhnMod36.Validate(JobCode.Payload(year, seq) + expected[^1]));
    }

    [Fact]
    public void Every_single_character_error_is_detected()
    {
        foreach (var (year, seq) in new[] { (2026, 42), (2026, 1), (2031, 98765) })
        {
            var full = JobCode.Payload(year, seq) + JobCode.CheckCharacter(year, seq);
            for (var i = 0; i < full.Length; i++)
            {
                foreach (var c in (i == full.Length - 1 ? JobCode.Alphabet : "0123456789"))
                {
                    if (c == full[i]) continue;
                    var typo = full[..i] + c + full[(i + 1)..];
                    Assert.False(LuhnMod36.Validate(typo), typo);
                }
            }
        }
    }

    [Fact]
    public void Adjacent_digit_swaps_are_detected()
    {
        var full = JobCode.Payload(2026, 4271) + JobCode.CheckCharacter(2026, 4271);
        for (var i = 0; i < full.Length - 2; i++)
        {
            if (full[i] == full[i + 1]) continue;
            var swapped = full[..i] + full[i + 1] + full[i] + full[(i + 2)..];
            Assert.False(LuhnMod36.Validate(swapped), swapped);
        }
    }

    [Theory]
    [InlineData("J", 2026, 1)]
    [InlineData("JOB1", 2026, 1)]
    [InlineData("job", 2026, 1)]
    [InlineData("JOB", 1999, 1)]
    [InlineData("JOB", 2026, 0)]
    [InlineData("JOB", 2026, 1_000_000)]
    public void Format_rejects_bad_parts(string prefix, int year, int seq) =>
        Assert.ThrowsAny<ArgumentException>(() => JobCode.Format(prefix, year, seq));
}
