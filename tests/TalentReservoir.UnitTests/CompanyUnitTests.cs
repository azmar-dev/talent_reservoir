using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Social;
using Xunit;

namespace TalentReservoir.UnitTests;

/// <summary>Companies inside the group (ADR 0026).</summary>
public sealed class CompanyUnitTests
{
    private static readonly OrgSettings Group = new()
    {
        Branding = new BrandingSettings { DisplayName = "Example Group", PrimaryColor = "#111111", AccentColor = "#222222" },
        CareersEmail = "jobs@group.example",
    };

    private static Company Acme(CompanySettings settings) =>
        new() { Name = "Acme Trading", JobCodePrefix = "ACME", SettingsJson = settings.ToJson() };

    [Fact]
    public void A_group_wide_job_shows_the_groups_brand()
    {
        var brand = PublicBrand.Of(Group, "Org", null);
        Assert.Equal(("Example Group", "#111111", "jobs@group.example", (Guid?)null), (brand.DisplayName, brand.PrimaryColor, brand.CareersEmail, brand.CompanyId));
        Assert.Equal("Org", PublicBrand.Of(Group with { Branding = Group.Branding with { DisplayName = "" } }, "Org", null).DisplayName);
    }

    [Fact]
    public void A_company_shows_its_own_values_and_the_groups_where_it_has_none()
    {
        var own = PublicBrand.Of(Group, "Org", Acme(new CompanySettings { PrimaryColor = "#AA0000", CareersEmail = "jobs@acme.example" }));
        Assert.Equal(("Acme Trading", "#AA0000", "#222222", "jobs@acme.example"), (own.DisplayName, own.PrimaryColor, own.AccentColor, own.CareersEmail));
        Assert.Same(Group.SocialCard, own.SocialCard);

        var design = new CardDesign { Layout = "banner" };
        var named = PublicBrand.Of(Group, "Org", Acme(new CompanySettings { DisplayName = "Acme", SocialCard = design }));
        Assert.Equal(("Acme", "jobs@group.example", "banner"), (named.DisplayName, named.CareersEmail, named.SocialCard.Layout));

        var applied = named.Apply(Group);
        Assert.Equal(("Acme", "#111111", "jobs@group.example"), (applied.Branding.DisplayName, applied.Branding.PrimaryColor, applied.CareersEmail));
        Assert.Equal(Group.JobCodePrefix, applied.JobCodePrefix); // everything else stays the group's
    }

    [Fact]
    public void Company_settings_are_validated_and_round_trip()
    {
        var errors = new Dictionary<string, string>();
        new CompanySettings { PrimaryColor = "red", CareersEmail = "nobody", DisplayName = new string('x', 121) }.Validate(errors);
        Assert.Equal(["careersEmail", "displayName", "primaryColor"], errors.Keys.Order());

        var s = new CompanySettings { DisplayName = "Acme", AccentColor = "#00FF00" };
        Assert.Equal(s, CompanySettings.FromJson(s.ToJson()));
        Assert.Equal(new CompanySettings(), CompanySettings.FromJson("{}"));
    }

    [Fact]
    public void The_same_number_under_two_prefixes_is_two_codes()
    {
        var found = JobCodeMatcher.Find($"RE: ACME-2026-0001 and BETA-2026-0001 and ACME-2026-0001", ["ACME", "BETA"]);
        Assert.Equal(["ACME", "BETA"], found.Select(f => f.Prefix));
    }
}
