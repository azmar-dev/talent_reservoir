using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Social;
using Xunit;

namespace TalentReservoir.UnitTests;

/// <summary>The job post image design (ADR 0025).</summary>
public sealed class CardDesignUnitTests
{
    private static Dictionary<string, string> Errors(CardDesign d)
    {
        var errors = new Dictionary<string, string>();
        d.Validate(errors);
        return errors;
    }

    [Fact]
    public void The_default_design_is_valid_classic_landscape_in_brand_colours()
    {
        var d = new CardDesign();
        Assert.Empty(Errors(d));
        Assert.Equal((1200, 630), d.PixelSize(SocialChannel.Facebook));
        Assert.Equal((1200, 627), d.PixelSize(SocialChannel.LinkedIn));
        Assert.Equal((1080, 1080), (d with { Size = "square" }).PixelSize(SocialChannel.LinkedIn));
        Assert.Equal((1080, 1350), (d with { Size = "portrait" }).PixelSize(SocialChannel.Facebook));
    }

    [Fact]
    public void Own_wording_wins_and_empty_wording_falls_back_to_the_layouts_built_in_words()
    {
        var d = new CardDesign
        {
            Layout = "banner",
            Words = new Dictionary<string, CardWords> { ["en"] = new() { Headline = "  Join us  ", Tagline = " " } },
        };
        var en = d.WordsFor("en");
        Assert.Equal("Join us", en.Headline);
        Assert.Equal(CardWords.Default("en", "banner").Tagline, en.Tagline);
        Assert.Equal("We're hiring now!", CardWords.Default("en", "banner").Headline);
        Assert.Equal("We're hiring", CardWords.Default("en", "classic").Headline);
        Assert.Equal(CardWords.Default("ar", "banner").Headline, d.WordsFor("ar").Headline);
    }

    [Fact]
    public void Highlights_use_the_language_then_English_and_an_empty_list_shows_none()
    {
        Assert.Equal(3, new CardDesign().HighlightsFor("ckb").Count);
        var d = new CardDesign
        {
            Highlights =
            [
                new() { Icon = "rocket", Labels = new Dictionary<string, string> { ["en"] = "Fast growth", ["ar"] = "نمو سريع" } },
                new() { Icon = "wallet", Labels = new Dictionary<string, string> { ["en"] = "Good pay" } },
                new() { Icon = "heart", Labels = new Dictionary<string, string>() },
            ],
        };
        Assert.Equal([("rocket", "نمو سريع"), ("wallet", "Good pay")], d.HighlightsFor("ar"));
        Assert.Empty((d with { Highlights = [] }).HighlightsFor("en"));
    }

    [Theory]
    [InlineData("layout")]
    [InlineData("size")]
    [InlineData("primary")]
    [InlineData("words")]
    [InlineData("headline")]
    [InlineData("highlights")]
    [InlineData("icon")]
    [InlineData("control")]
    [InlineData("bidi")]
    [InlineData("zero-width")]
    [InlineData("null-words")]
    [InlineData("null-highlight")]
    public void Bad_designs_are_refused(string what)
    {
        var d = what switch
        {
            "layout" => new CardDesign { Layout = "fancy" },
            "size" => new CardDesign { Size = "huge" },
            "primary" => new CardDesign { UseBrandColors = false, Primary = "blue" },
            "words" => new CardDesign { Words = new Dictionary<string, CardWords> { ["fr"] = new() { Headline = "x" } } },
            "headline" => new CardDesign { Words = new Dictionary<string, CardWords> { ["en"] = new() { Headline = new string('x', 61) } } },
            "highlights" => new CardDesign { Highlights = [.. Enumerable.Repeat(new CardHighlight(), 4)] },
            "icon" => new CardDesign { Highlights = [new() { Icon = "megaphone" }] }, // a layout icon, not a highlight
            "bidi" => new CardDesign { Words = new Dictionary<string, CardWords> { ["en"] = new() { Tagline = "Join \u202Eus" } } },
            "zero-width" => new CardDesign { Highlights = [new() { Icon = "star", Labels = new Dictionary<string, string> { ["en"] = "Great\u200Bteam" } }] },
            "null-words" => new CardDesign { Words = null! },
            "null-highlight" => new CardDesign { Highlights = [null!] },
            _ => new CardDesign { Words = new Dictionary<string, CardWords> { ["en"] = new() { Button = "Apply\nnow" } } },
        };
        Assert.NotEmpty(Errors(d));
    }

    [Fact]
    public void Organization_settings_check_the_card_design_and_keep_it_through_JSON()
    {
        var settings = new OrgSettings { Branding = new BrandingSettings { DisplayName = "Example" }, SocialCard = new CardDesign { Layout = "split", Size = "square" } };
        var back = OrgSettings.FromJson(settings.ToJson());
        Assert.Equal("split", back.SocialCard.Layout);
        Assert.Equal("square", back.SocialCard.Size);
        Assert.Contains((settings with { SocialCard = settings.SocialCard with { Layout = "x" } }).Validate().Keys, k => k.StartsWith("socialCard", StringComparison.Ordinal));
    }
}
