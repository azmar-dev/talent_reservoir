using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentReservoir.Api.Endpoints;
using TalentReservoir.Api.Security;

namespace TalentReservoir.UnitTests;

/// <summary>ADR 0021 / review L1: the ceremony state answers once even when the cookie itself is replayed.</summary>
public sealed class PasskeyCeremonyTests
{
    private sealed class Dev : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    private static (PasskeyCeremony Ceremony, TestClock Clock) Create()
    {
        var clock = new TestClock(T0);
        return (new PasskeyCeremony(new EphemeralDataProtectionProvider(), new Dev(), clock), clock);
    }

    private static string Started(PasskeyCeremony ceremony, string kind, Guid? user, string state)
    {
        var http = new DefaultHttpContext();
        ceremony.Start(http, kind, user, state);
        var header = http.Response.Headers.SetCookie.ToString();
        return header[..header.IndexOf(';', StringComparison.Ordinal)]; // name=value
    }

    private static string? Take(PasskeyCeremony ceremony, string cookie, string kind, Guid? user = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = cookie;
        return ceremony.Take(http, kind, user);
    }

    [Fact]
    public void A_replayed_cookie_is_refused_the_second_time()
    {
        var (ceremony, _) = Create();
        var cookie = Started(ceremony, PasskeyCeremony.SignIn, null, "challenge-state");
        Assert.Equal("challenge-state", Take(ceremony, cookie, PasskeyCeremony.SignIn));
        Assert.Null(Take(ceremony, cookie, PasskeyCeremony.SignIn));
    }

    [Fact]
    public void The_state_is_bound_to_its_kind_and_user()
    {
        var (ceremony, _) = Create();
        var alice = Guid.NewGuid();
        Assert.Null(Take(ceremony, Started(ceremony, PasskeyCeremony.SecondStep, alice, "s"), PasskeyCeremony.SignIn));
        Assert.Null(Take(ceremony, Started(ceremony, PasskeyCeremony.SecondStep, alice, "s"), PasskeyCeremony.SecondStep, Guid.NewGuid()));
        Assert.Equal("s", Take(ceremony, Started(ceremony, PasskeyCeremony.SecondStep, alice, "s"), PasskeyCeremony.SecondStep, alice));
        Assert.Null(Take(ceremony, "talent-reservoir-passkey=not-protected", PasskeyCeremony.SignIn));
    }

    [Theory]
    [InlineData("Work laptop", true)]
    [InlineData("Ноутбук 🔑", true)]
    [InlineData("evil‮txt.exe", false)] // right-to-left override
    [InlineData("zero​width", false)]
    [InlineData("line\nbreak", false)]
    [InlineData("   ", false)]
    public void Passkey_names_are_plain_text(string name, bool ok) => Assert.Equal(ok, PasskeyEndpoints.PlainName(name));
}
