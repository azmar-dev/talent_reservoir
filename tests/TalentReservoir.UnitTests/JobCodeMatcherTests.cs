using TalentReservoir.Domain.Jobs;

namespace TalentReservoir.UnitTests;

/// <summary>
/// Real-world subject variants (doc 10 Phase 2: at least 40). Valid codes used here:
/// JOB-2026-0042-C, JOB-2026-0001-I, JOB-2026-0007-6, JOB-2026-0421-8, JOB-2025-0123-C.
/// Expected: "none", or "year/seq" (no check), or "year/seq/X+" (check X, valid) or "year/seq/X-" (check X, invalid).
/// </summary>
public sealed class JobCodeMatcherTests
{
    private static readonly string[] Job = ["JOB"];

    public static TheoryData<string, string> Subjects => new()
    {
        // canonical and case
        { "JOB-2026-0042-C", "2026/42/C+" },
        { "job-2026-0042-c", "2026/42/C+" },
        { "Job-2026-0042-C Accountant", "2026/42/C+" },
        // the examples from the build plan
        { "RE: FW: job-2026-42 accountant", "2026/42" },
        { "[JOB 2026 0042 K]", "2026/42/K-" },
        { "[JOB 2026 0042 C]", "2026/42/C+" },
        { "JOB-2026-0042 Accountant", "2026/42" }, // the "A" is not a check character
        { "JOB-2026-0042 accountant", "2026/42" },
        // separators
        { "JOB_2026_0042_C", "2026/42/C+" },
        { "JOB 2026-0042-c Accountant position", "2026/42/C+" },
        { "JOB20260042C", "2026/42/C+" },
        { "JOB-2026-0042C", "2026/42/C+" },
        { "Application JOB2026-42", "2026/42" },
        { "Re: job 2026 0042", "2026/42" },
        { "JOB-2026-0042_C_Accountant", "2026/42/C+" },
        { "JOB 2026 0042 C", "2026/42/C+" }, // no-break spaces
        // digit check characters and digits run together
        { "JOB-2026-0007-6", "2026/7/6+" },
        { "JOB 2026 0007 6 Driver", "2026/7/6+" },
        { "JOB202600076", "2026/7/6+" },
        { "JOB-2026-00076", "2026/7/6+" },
        { "JOB-2026-04218", "2026/421/8+" },
        { "JOB-2026-0421-8", "2026/421/8+" },
        { "JOB-2026-00427", "2026/427" }, // 0042 + 7 does not validate, so it is read as sequence 427
        { "JOB-2026-0042-C1", "2026/42" }, // "C1" is a word, not a check character
        // punctuation around the code
        { "(JOB-2026-0042-C)", "2026/42/C+" },
        { "#JOB-2026-0042-C", "2026/42/C+" },
        { "JOB-2026-0042-C.", "2026/42/C+" },
        { "Fwd: Application for JOB-2026-0001-I - Sales", "2026/1/I+" },
        { "JOB-2025-0123-C", "2025/123/C+" },
        { "JOB-2026-1", "2026/1" },
        { "JOB-2026-0042 A", "2026/42/A-" },
        { "JOB-2026-0042-K Accountant", "2026/42/K-" },
        // Unicode: dashes, digits, bidi marks, full width, Arabic text around the code
        { "JOB–2026–0042–C", "2026/42/C+" },
        { "JOB—2026—0042—C", "2026/42/C+" },
        { "JOB-٢٠٢٦-٠٠٤٢-C", "2026/42/C+" },
        { "JOB-۲۰۲۶-۰۰۴۲-C", "2026/42/C+" },
        { "طلب وظيفة JOB-2026-0042-C محاسب", "2026/42/C+" },
        { "وظيفةJOB-2026-0042-C", "2026/42/C+" },
        { "‏JOB-2026-0042-C‏", "2026/42/C+" },
        { "JOB‎-2026-‎0042-C", "2026/42/C+" },
        { "ＪＯＢ－２０２６－００４２－Ｃ", "2026/42/C+" },
        { "السيرة الذاتية - job ٢٠٢٦ ٤٢", "2026/42" },
        // not codes
        { "XJOB-2026-0042-C", "none" },
        { "AJOB 2026 0042", "none" },
        { "JOBS-2026-0042", "none" },
        { "jobJOB-2026-0042-C", "none" },
        { "JOB-1999-0042", "none" },
        { "JOB-2026-0000", "none" },
        { "JOB-2026", "none" },
        { "Applying for the accountant job", "none" },
        { "My job 2026 plans", "none" },
        { "", "none" },
    };

    [Theory]
    [MemberData(nameof(Subjects))]
    public void Finds_the_code_in_the_subject(string subject, string expected)
    {
        var matches = JobCodeMatcher.Find(subject, Job);
        if (expected == "none")
        {
            Assert.Empty(matches);
            return;
        }
        var m = Assert.Single(matches);
        var parts = expected.Split('/');
        Assert.Equal(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), m.Year);
        Assert.Equal(int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), m.Seq);
        if (parts.Length == 2)
        {
            Assert.Null(m.Check);
            Assert.False(m.CheckValid);
        }
        else
        {
            Assert.Equal(parts[2][0], m.Check);
            Assert.Equal(parts[2][1] == '+', m.CheckValid);
        }
        Assert.Equal("JOB", m.Prefix);
    }

    [Fact]
    public void Has_at_least_forty_subjects() => Assert.True(Subjects.Count >= 40);

    [Fact]
    public void Two_different_codes_are_both_reported()
    {
        var matches = JobCodeMatcher.Find("JOB-2026-0042-C and JOB-2026-0001-I", Job);
        Assert.Equal([42, 1], matches.Select(m => m.Seq));
    }

    [Fact]
    public void The_same_code_twice_is_reported_once_preferring_a_valid_check()
    {
        var m = Assert.Single(JobCodeMatcher.Find("RE: JOB-2026-42 / JOB-2026-0042-C", Job));
        Assert.True(m.CheckValid);
        Assert.Equal("JOB-2026-0042-C", m.Canonical);
    }

    [Fact]
    public void Uses_the_organizations_prefixes()
    {
        Assert.Empty(JobCodeMatcher.Find("HR-2026-0042-C", Job));
        Assert.Equal("HR", Assert.Single(JobCodeMatcher.Find("hr 2026 0042 c", ["HR"])).Prefix);
        var both = JobCodeMatcher.Find("JOB-2026-0001-I, HR-2026-0042-C", ["JOB", "HR"]);
        Assert.Equal(["JOB", "HR"], both.Select(m => m.Prefix));
        Assert.Empty(JobCodeMatcher.Find("JOB-2026-0042-C", ["bad prefix!", "J"]));
    }

    [Fact]
    public void Very_long_input_is_bounded()
    {
        var subject = new string('9', 100_000) + " JOB-2026-0042-C";
        Assert.Empty(JobCodeMatcher.Find(subject, Job)); // the code lies beyond MaxInputLength
        Assert.Single(JobCodeMatcher.Find(new string('-', 1500) + "JOB-2026-0042-C", Job));
    }
}
