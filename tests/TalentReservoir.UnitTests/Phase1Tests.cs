using System.Text;
using TalentReservoir.Api.Endpoints;
using TalentReservoir.Application.Export;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Messaging;

namespace TalentReservoir.UnitTests;

public sealed class TotpTests
{
    // RFC 6238 Appendix B, SHA-1 seed; the 6-digit code is the last 6 digits of the 8-digit vector.
    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    public void Matches_rfc6238_vectors(long unixSeconds, string expected)
    {
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(expected, Totp.Compute(key, Totp.CounterAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds))));
    }

    [Fact]
    public void Verify_accepts_one_step_of_drift_and_nothing_more()
    {
        var secret = Totp.NewSecret();
        var key = Base32.Decode(secret);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var counter = Totp.CounterAt(now);
        Assert.True(Totp.Verify(secret, Totp.Compute(key, counter), now));
        Assert.True(Totp.Verify(secret, Totp.Compute(key, counter - 1), now));
        Assert.True(Totp.Verify(secret, Totp.Compute(key, counter + 1), now));
        Assert.False(Totp.Verify(secret, Totp.Compute(key, counter + 2), now));
        Assert.False(Totp.Verify(secret, "", now));
        Assert.False(Totp.Verify(secret, "12345a", now));
        Assert.False(Totp.Verify(secret, null, now));
    }

    [Fact]
    public void Provisioning_uri_is_an_otpauth_uri()
    {
        var uri = Totp.ProvisioningUri("Product Name", "a.user@example.test", "ABCDEFGH");
        Assert.StartsWith("otpauth://totp/Product%20Name:a.user%40example.test?secret=ABCDEFGH&issuer=Product%20Name", uri, StringComparison.Ordinal);
    }
}

public sealed class Base32Tests
{
    [Theory] // RFC 4648 §10 (without padding)
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Round_trips_rfc4648_vectors(string plain, string encoded)
    {
        Assert.Equal(encoded, Base32.Encode(Encoding.ASCII.GetBytes(plain)));
        Assert.Equal(plain, Encoding.ASCII.GetString(Base32.Decode(encoded)));
        Assert.Equal(plain, Encoding.ASCII.GetString(Base32.Decode(encoded.ToLowerInvariant() + "==")));
    }

    [Fact]
    public void Rejects_invalid_characters() => Assert.Throws<FormatException>(() => Base32.Decode("MZ1W"));
}

public sealed class SecureTokenTests
{
    [Fact]
    public void Recovery_code_hash_ignores_case_and_separators()
    {
        Assert.Equal(SecureTokens.HashRecoveryCode("abcde-12345"), SecureTokens.HashRecoveryCode("ABCDE12345"));
        Assert.Equal(SecureTokens.HashRecoveryCode("abcde-12345"), SecureTokens.HashRecoveryCode(" abc de 123 45 "));
        Assert.NotEqual(SecureTokens.HashRecoveryCode("abcde-12345"), SecureTokens.HashRecoveryCode("abcde-12346"));
        Assert.DoesNotContain("ABCDE", SecureTokens.HashRecoveryCode("abcde-12345"), StringComparison.Ordinal);
    }

    [Fact]
    public void Peppered_recovery_code_hash_is_keyed_and_marked()
    {
        const string pepper = "0123456789abcdef0123456789abcdef";
        var peppered = SecureTokens.HashRecoveryCode("abcde-12345", pepper);
        Assert.StartsWith("h1:", peppered, StringComparison.Ordinal);
        Assert.Equal(peppered, SecureTokens.HashRecoveryCode("ABCDE12345", pepper));
        Assert.NotEqual(peppered, SecureTokens.HashRecoveryCode("abcde-12345", pepper + "x"));
        Assert.NotEqual(peppered[3..], SecureTokens.HashRecoveryCode("abcde-12345")); // not the plain hash
    }

    [Fact]
    public void Tokens_are_url_safe_and_unique()
    {
        var a = SecureTokens.NewToken();
        Assert.Matches("^[A-Za-z0-9_-]{43}$", a);
        Assert.NotEqual(a, SecureTokens.NewToken());
        Assert.Equal(32, SecureTokens.Hash(a).Length);
    }
}

public sealed class PasswordPolicyTests
{
    [Theory]
    [InlineData("password1234")]
    [InlineData("PASSWORD1234")]
    [InlineData("qwertyuiop123")]
    public void Common_passwords_are_listed(string password) => Assert.True(CommonPasswordValidator.IsCommon(password));

    [Fact]
    public void A_long_unusual_passphrase_is_not_common() => Assert.False(CommonPasswordValidator.IsCommon("Sunlit-Harbor-Quietly-47"));
}

public sealed class UserSessionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Sliding_and_absolute_lifetimes_apply()
    {
        var s = new UserSession { CreatedAt = T0, LastSeenAt = T0 };
        Assert.True(s.IsActiveAt(T0.AddHours(7.9)));
        Assert.False(s.IsActiveAt(T0.AddHours(8)));            // idle 8 h
        s.LastSeenAt = T0.AddHours(11.5);
        Assert.True(s.IsActiveAt(T0.AddHours(11.9)));
        Assert.False(s.IsActiveAt(T0.AddHours(12)));           // 12 h absolute even when active
    }

    [Fact]
    public void Revoked_sessions_are_inactive_and_revoke_is_idempotent()
    {
        var s = new UserSession { CreatedAt = T0, LastSeenAt = T0 };
        s.Revoke(T0.AddMinutes(1), "logout");
        s.Revoke(T0.AddMinutes(2), "other");
        Assert.Equal("logout", s.RevokedReason);
        Assert.False(s.IsActiveAt(T0.AddMinutes(3)));
    }

    [Fact]
    public void Step_up_lasts_ten_minutes()
    {
        var s = new UserSession { CreatedAt = T0, LastSeenAt = T0, StepUpAt = T0 };
        Assert.True(s.HasStepUpAt(T0.AddMinutes(9)));
        Assert.False(s.HasStepUpAt(T0.AddMinutes(10)));
        Assert.False(new UserSession { CreatedAt = T0, LastSeenAt = T0 }.HasStepUpAt(T0));
    }
}

public sealed class OrgSettingsTests
{
    private static OrgSettings Valid => new() { Branding = new BrandingSettings { DisplayName = "Acme" } };

    [Fact]
    public void Defaults_with_a_display_name_are_valid() => Assert.Empty(Valid.Validate());

    [Theory]
    [InlineData("jobCodePrefix")]
    [InlineData("branding.primaryColor")]
    [InlineData("defaultTimeZone")]
    [InlineData("defaultPhoneRegion")]
    [InlineData("careersEmail")]
    public void Invalid_values_are_reported(string field)
    {
        var s = field switch
        {
            "jobCodePrefix" => Valid with { JobCodePrefix = "job-1" },
            "branding.primaryColor" => Valid with { Branding = Valid.Branding with { PrimaryColor = "red" } },
            "defaultTimeZone" => Valid with { DefaultTimeZone = "Mars/Olympus" },
            "defaultPhoneRegion" => Valid with { DefaultPhoneRegion = "IRQ" },
            _ => Valid with { CareersEmail = "not-an-email" },
        };
        Assert.Contains(field, s.Validate().Keys);
    }

    [Fact]
    public void Json_round_trips_in_snake_case()
    {
        var s = Valid with { JobCodePrefix = "HR", CareersEmail = "careers@example.test" };
        var json = s.ToJson();
        Assert.Contains("\"job_code_prefix\":\"HR\"", json, StringComparison.Ordinal);
        Assert.Equal(s.JobCodePrefix, OrgSettings.FromJson(json).JobCodePrefix);
        Assert.Equal(s.CareersEmail, OrgSettings.FromJson(json).CareersEmail);
        Assert.Equal("JOB", OrgSettings.FromJson("{}").JobCodePrefix);
    }
}

public sealed class CsvTests
{
    [Theory] // doc 06 §9; every cell is quoted (review B-M1)
    [InlineData("=1+1", "\"'=1+1\"")]
    [InlineData("+1", "\"'+1\"")]
    [InlineData("-1", "\"'-1\"")]
    [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
    [InlineData("\tx", "\"'\tx\"")]
    [InlineData("plain", "\"plain\"")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=a,\"b\"", "\"'=a,\"\"b\"\"\"")]
    [InlineData(null, "\"\"")]
    [InlineData("\rx", "\"'\rx\"")]
    [InlineData("  =cmd", "\"'  =cmd\"")]
    [InlineData("\u00A0-2", "\"'\u00A0-2\"")]
    [InlineData("\uFEFF@x", "\"'\uFEFF@x\"")]
    [InlineData("\u200D\u2060=x", "\"'\u200D\u2060=x\"")]
    [InlineData("\u3000+x", "\"'\u3000+x\"")]
    [InlineData("\uFF1DHYPERLINK()", "\"'\uFF1DHYPERLINK()\"")]
    [InlineData("Ali;=HYPERLINK(1)", "\"Ali;=HYPERLINK(1)\"")]
    [InlineData("a-b", "\"a-b\"")]
    [InlineData("line1\nline2", "\"line1\nline2\"")]
    [InlineData("كوردی", "\"كوردی\"")]
    public void Cells_are_neutralised_and_quoted(string? input, string expected) => Assert.Equal(expected, Csv.Cell(input));

    [Fact]
    public void Document_has_bom_header_and_crlf_rows()
    {
        var bytes = Csv.Document(["A", "B"], [["=x", null], ["1", "y,z"]]);
        Assert.Equal(Csv.Bom, bytes[..3]);
        Assert.Equal("\"A\",\"B\"\r\n\"'=x\",\"\"\r\n\"1\",\"y,z\"\r\n", Encoding.UTF8.GetString(bytes[3..]));
    }
}

public sealed class EmailTemplateTests
{
    [Fact]
    public void Variables_are_html_encoded_and_the_link_is_in_both_parts()
    {
        var mail = EmailTemplates.Invite("<script>Org</script>", "https://talent.test/accept-invite#token=a&b", DateTimeOffset.UnixEpoch);
        Assert.DoesNotContain("<script>", mail.Html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", mail.Html, StringComparison.Ordinal);
        Assert.Contains("https://talent.test/accept-invite#token=a&b", mail.Text, StringComparison.Ordinal);
        Assert.Contains("accept-invite#token=a&amp;b", mail.Html, StringComparison.Ordinal);
    }
}

public sealed class RolesTests
{
    [Fact]
    public void Only_the_three_roles_are_valid()
    {
        Assert.True(Roles.IsValid("Admin"));
        Assert.False(Roles.IsValid("admin"));
        Assert.False(Roles.IsValid("Owner"));
        Assert.False(Roles.IsValid(null));
    }
}

public sealed class ProductionSettingsTests
{
    private static TalentReservoir.Infrastructure.Configuration.TalentReservoirSettings Load(Dictionary<string, string?> values)
    {
        values["TALENT_RESERVOIR_DB_APP"] = "Host=x;Database=y;Username=z";
        var config = Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(new Microsoft.Extensions.Configuration.ConfigurationBuilder(), values).Build();
        return TalentReservoir.Infrastructure.Configuration.TalentReservoirSettings.From(config);
    }

    [Fact]
    public void Missing_network_settings_are_reported()
    {
        Assert.Equal(3, Load([]).ProductionNetworkProblems().Count);
        Assert.Single(Load(new() { ["TALENT_RESERVOIR_PUBLIC_URL"] = "http://cv.example.test", ["TALENT_RESERVOIR_ALLOWED_NETWORKS"] = "10.0.0.0/8",
            ["TALENT_RESERVOIR_KNOWN_PROXIES"] = "10.0.0.2" }).ProductionNetworkProblems());
        Assert.Empty(Load(new() { ["TALENT_RESERVOIR_PUBLIC_URL"] = "https://cv.example.test", ["TALENT_RESERVOIR_ALLOWED_NETWORKS"] = "10.0.0.0/8, 192.168.50.0/24",
            ["TALENT_RESERVOIR_KNOWN_PROXIES"] = "10.0.0.2" }).ProductionNetworkProblems());
    }
}

public sealed class EmailAddressRulesTests
{
    [Theory]
    [InlineData("a.user@example.test", true)]
    [InlineData("first+tag@sub.example.test", true)]
    [InlineData("\"x@example.com", false)]
    [InlineData("x(@example.com", false)]
    [InlineData("Name <x@example.com>", false)]
    [InlineData("x@example.com\r\nBcc: y@example.com", false)]
    [InlineData(" x@example.com", false)]
    [InlineData("@example.com", false)]
    [InlineData("x@", false)]
    [InlineData("", false)]
    public void Only_plain_deliverable_addresses_pass(string address, bool valid) =>
        Assert.Equal(valid, TalentReservoir.Infrastructure.Messaging.EmailAddressRules.IsValid(address));
}
