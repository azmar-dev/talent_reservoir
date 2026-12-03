using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Organizations;

namespace TalentReservoir.UnitTests;

public sealed class BrandingSettingsTests
{
    private static OrgSettings With(BrandingSettings b) => new() { Branding = b with { DisplayName = "Example" } };

    [Fact]
    public void Defaults_are_neutral_and_valid()
    {
        var b = new BrandingSettings { DisplayName = "Example" };
        Assert.Null(b.PrimaryColor);
        Assert.Equal(("system", "system", "soft", "plain", "light"), (b.HeadingFont, b.BodyFont, b.CornerStyle, b.HeaderStyle, b.DefaultMode));
        Assert.Empty(With(b).Validate());
    }

    [Theory]
    [InlineData("red")]
    [InlineData("#12345")]
    [InlineData("#1234567")]
    [InlineData("#12345g")]
    [InlineData("url(x)")]
    public void Colours_must_be_six_digit_hex(string value)
    {
        var errors = With(new BrandingSettings { AccentColor = value, MutedColor = value }).Validate();
        Assert.Contains("branding.accentColor", errors.Keys);
        Assert.Contains("branding.mutedColor", errors.Keys);
    }

    [Theory]
    [InlineData("Comic Sans")]
    [InlineData("inter; } body { display:none")]
    [InlineData("")]
    public void Fonts_are_keys_from_the_bundled_list_only(string font)
    {
        var errors = With(new BrandingSettings { HeadingFont = font }).Validate();
        Assert.Contains("branding.headingFont", errors.Keys);
    }

    [Fact]
    public void Style_options_are_closed_lists()
    {
        var errors = With(new BrandingSettings { CornerStyle = "wavy", HeaderStyle = "glass", DefaultMode = "sepia" }).Validate();
        Assert.Contains("branding.cornerStyle", errors.Keys);
        Assert.Contains("branding.headerStyle", errors.Keys);
        Assert.Contains("branding.defaultMode", errors.Keys);
    }

    [Fact]
    public void Settings_round_trip_through_json_and_old_fields_are_ignored()
    {
        var s = With(new BrandingSettings { PrimaryColor = "#14213D", HeadingFont = "jetbrains-mono", DefaultMode = "system" });
        Assert.Equal(s.Branding, OrgSettings.FromJson(s.ToJson()).Branding);
        var legacy = OrgSettings.FromJson("""{"branding":{"display_name":"X","secondary_color":"#000000","font_family":"Arial","logo_media_key":"k"}}""");
        Assert.Equal("X", legacy.Branding.DisplayName);
        Assert.Empty(legacy.Validate());
    }

    [Fact]
    public void Storage_keys_are_content_addressed_per_org()
    {
        var org = Guid.Parse("0193a000-0000-7000-8000-000000000001");
        byte[] sha = [0xAB, 0x01];
        Assert.Equal("0193a000000070008000000000000001/media/ab01", MediaAsset.QuarantineKey(org, sha));
        Assert.Equal("0193a000000070008000000000000001/branding/ab01.png", MediaAsset.ResultKeyFor(org, sha));
        Assert.DoesNotContain("image/svg+xml", MediaAsset.AllowedContentTypes.Keys);
    }
}
