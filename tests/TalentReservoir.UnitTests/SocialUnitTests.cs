using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Social;
using Xunit;

namespace TalentReservoir.UnitTests;

/// <summary>Phase 10: post rules (doc 07 §2, ADR 0017).</summary>
public sealed class SocialUnitTests
{
    private const string Code = "HR-2026-0014-B";

    [Theory]
    [InlineData("Apply with HR-2026-0014-B – Accountant", true)]
    [InlineData("apply with hr-2026-0014-b", true)]
    [InlineData("Apply with HR-2026-0014", false)] // the check character is part of the ID
    [InlineData("Apply with HR-2026-0041-B", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_post_must_contain_the_exact_job_id(string? text, bool ok) => Assert.Equal(ok, PostRules.ContainsJobCode(text, Code));

    [Fact]
    public void Publishing_is_blocked_without_the_job_id_with_the_placeholder_or_when_too_long()
    {
        Assert.Contains("Job ID HR-2026-0014-B", PostRules.CheckPublishable("We are hiring an accountant.", Code, SocialChannel.Facebook));
        Assert.NotNull(PostRules.CheckPublishable($"{Code} {PostRules.ApplyPlaceholder}", Code, SocialChannel.Facebook));
        Assert.NotNull(PostRules.CheckPublishable(Code + new string('x', 5001), Code, SocialChannel.Facebook));
        Assert.NotNull(PostRules.CheckPublishable(Code + new string('x', 3001), Code, SocialChannel.LinkedIn));
        Assert.Null(PostRules.CheckPublishable(Code + new string('x', 3001), Code, SocialChannel.Facebook));
        Assert.NotNull(PostRules.CheckPublishable("  ", Code, SocialChannel.LinkedIn));
        Assert.Null(PostRules.CheckPublishable("Apply: " + Code, Code, SocialChannel.Facebook));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    [InlineData("ckb")]
    public void Apply_lines_and_template_texts_always_carry_the_job_id(string lang)
    {
        var line = PostRules.ApplyLine(lang, "careers@example.com", Code, "Accountant");
        Assert.Contains(Code, line);
        Assert.Contains("careers@example.com", line);
        Assert.Contains(Code, PostRules.ApplyLine(lang, null, Code, "Accountant"));
        Assert.DoesNotContain("@", PostRules.ApplyLine(lang, " ", Code, "Accountant"));
        var job = new PostJobFacts("Accountant", "Erbil", "Finance", EmploymentType.FullTime, Seniority.Senior, new DateOnly(2027, 1, 31), "Keeps the books.", "- IFRS");
        foreach (var channel in new[] { SocialChannel.Facebook, SocialChannel.LinkedIn })
            Assert.Null(PostRules.CheckPublishable(PostRules.TemplateText(lang, "Example Group", job, line, PostRules.MaxChars(channel)), Code, channel));
        Assert.Contains(Code, PostRules.FilledText(lang, "Accountant", Code));
    }

    [Fact]
    public void The_template_post_carries_the_whole_job_as_plain_text()
    {
        var line = PostRules.ApplyLine("en", "careers@example.com", Code, "Accountant");
        var job = new PostJobFacts("Accountant", "Erbil", "Finance", EmploymentType.FullTime, Seniority.Mid, new DateOnly(2027, 1, 31),
            "## The role\nKeeps the **books** and closes the month.", "- IFRS reporting\n* 3 years in audit\n- See [the guide](https://example.com/g)");
        var text = PostRules.TemplateText("en", "Example Group", job, line, 5000);
        Assert.Equal("""
            Example Group is hiring: Accountant in Erbil.
            Department: Finance
            Employment type: Full time
            Level: Mid-level
            Apply by: 2027-01-31

            About the role:
            The role
            Keeps the books and closes the month.

            Requirements:
            • IFRS reporting
            • 3 years in audit
            • See the guide (https://example.com/g)


            """ + line, text);
    }

    [Fact]
    public void A_job_too_long_for_linkedin_is_shortened_description_first_and_keeps_the_job_id()
    {
        var line = PostRules.ApplyLine("en", "careers@example.com", Code, "Accountant");
        var description = string.Join("\n", Enumerable.Range(1, 120).Select(i => $"Duty number {i} of the role, described at some length."));
        var requirements = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"- Requirement {i}"));
        var job = new PostJobFacts("Accountant", null, null, null, null, null, description, requirements);
        var text = PostRules.TemplateText("en", "Example Group", job, line, PostRules.MaxChars(SocialChannel.LinkedIn));
        Assert.Null(PostRules.CheckPublishable(text, Code, SocialChannel.LinkedIn));
        Assert.Contains("• Requirement 30", text);        // every requirement kept
        Assert.Contains("…", text);                       // the description was cut
        Assert.EndsWith(line, text);
    }

    [Fact]
    public void The_apply_line_replaces_the_placeholder_or_is_appended()
    {
        Assert.Equal("Join us.\n\nLINE\n#jobs", PostRules.InsertApplyLine("Join us.\n\n{{APPLY}}\n#jobs", "LINE"));
        Assert.Equal("Join us.\n\nLINE", PostRules.InsertApplyLine("  Join us.  ", "LINE"));
    }

    [Theory]
    [InlineData(SocialChannel.Facebook, "https://www.facebook.com/examplepage", true)]
    [InlineData(SocialChannel.Facebook, "https://facebook.com/123_456", true)]
    [InlineData(SocialChannel.Facebook, "https://m.facebook.com/story.php?id=1", true)]
    [InlineData(SocialChannel.Facebook, "http://www.facebook.com/examplepage", false)]
    [InlineData(SocialChannel.Facebook, "https://facebook.com.evil.example/x", false)]
    [InlineData(SocialChannel.Facebook, "https://evilfacebook.com/x", false)]
    [InlineData(SocialChannel.Facebook, "https://user@www.facebook.com/x", false)]
    [InlineData(SocialChannel.Facebook, "https://www.facebook.com:8443/x", false)]
    [InlineData(SocialChannel.Facebook, "javascript:alert(1)", false)]
    [InlineData(SocialChannel.LinkedIn, "https://www.linkedin.com/feed/update/urn:li:share:1/", true)]
    [InlineData(SocialChannel.LinkedIn, "https://www.facebook.com/x", false)]
    [InlineData(SocialChannel.LinkedIn, "", false)]
    public void Page_and_post_addresses_must_be_https_on_the_channels_own_domain(SocialChannel channel, string url, bool ok) =>
        Assert.Equal(ok, PostRules.IsChannelUrl(channel, url));

    [Fact]
    public void LinkedIn_commentary_escapes_reserved_characters_and_keeps_hashtags()
    {
        Assert.Equal(@"Apply \(now\) \[x\] a\_b \@x \<y\> \*z\* \~ \| \\ \{\}", PostRules.EscapeLinkedInCommentary(@"Apply (now) [x] a_b @x <y> *z* ~ | \ {}"));
        Assert.Equal(@"Hiring {hashtag|\#|jobs} {hashtag|\#|Erbil\_jobs} C\#", PostRules.EscapeLinkedInCommentary("Hiring #jobs #Erbil_jobs C#"));
        Assert.Equal("{hashtag|\\#|وظائف}", PostRules.EscapeLinkedInCommentary("#وظائف"));
    }

    [Fact]
    public void Languages_and_sizes()
    {
        Assert.True(PostRules.IsLanguage("ckb"));
        Assert.False(PostRules.IsLanguage("fr"));
        Assert.True(PostRules.IsRightToLeft("ar"));
        Assert.False(PostRules.IsRightToLeft("en"));
        Assert.Equal((1200, 627), PostRules.CardSize(SocialChannel.LinkedIn));
        Assert.Equal((1200, 630), PostRules.CardSize(SocialChannel.Facebook));
    }

    [Fact]
    public void Disconnect_forgets_tokens_and_the_flow_but_keeps_app_credentials()
    {
        var a = new SocialAccount
        {
            Channel = SocialChannel.Facebook, AppId = "123", AppSecretEncrypted = [1], ExternalId = "p1", TokenEncrypted = [2], RefreshTokenEncrypted = [3],
            StateHash = [4], PendingEncrypted = [5], ConnectState = SocialConnectState.Connected, Capability = SocialCapability.Api, PageUrl = "https://facebook.com/x",
        };
        a.Disconnect();
        Assert.Null(a.TokenEncrypted);
        Assert.Null(a.RefreshTokenEncrypted);
        Assert.Null(a.StateHash);
        Assert.Null(a.PendingEncrypted);
        Assert.Null(a.ExternalId);
        Assert.Equal(SocialCapability.NotConfigured, a.Capability);
        Assert.Equal("123", a.AppId);
        Assert.NotNull(a.AppSecretEncrypted);
        Assert.Equal("https://facebook.com/x", a.PageUrl);
    }
}
