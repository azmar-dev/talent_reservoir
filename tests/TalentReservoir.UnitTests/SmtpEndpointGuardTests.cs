using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Messaging;

namespace TalentReservoir.UnitTests;

public sealed class SmtpEndpointGuardTests
{
    private static readonly IReadOnlyList<ImapPrivateHost> Listed = ImapSettings.Parse("relay.lan, 10.0.0.9:2525").PrivateHosts;

    [Theory]
    [InlineData("smtp.example.com", 587, null)]
    [InlineData("smtp.example.com", 465, null)]
    [InlineData("smtp.example.com", 2525, "smtpPort")]
    [InlineData("10.0.0.5", 587, "smtpHost")]
    [InlineData("169.254.169.254", 587, "smtpHost")]
    [InlineData("postgres", 587, "smtpHost")]
    [InlineData("mail.internal", 587, "smtpHost")]
    [InlineData("relay.lan", 25, null)]         // listed without a port: submission ports
    [InlineData("relay.lan", 2525, "smtpPort")]
    [InlineData("10.0.0.9", 2525, null)]        // listed with its port
    [InlineData("10.0.0.9", 587, "smtpHost")]
    public void Form_check(string host, int port, string? expectedField)
    {
        var error = SmtpEndpointGuard.FormError(Listed, host, port, out var field);
        if (expectedField is null) Assert.Null(error);
        else
        {
            Assert.NotNull(error);
            Assert.Equal(expectedField, field);
        }
    }

    [Fact]
    public async Task A_private_address_is_refused_before_connecting()
    {
        var e = await Assert.ThrowsAsync<TalentReservoir.Application.Abstractions.EmailSendException>(
            () => SmtpEndpointGuard.ConnectAsync([], "127.0.0.1", 587, default));
        Assert.Contains("not found on the internet", e.Message, StringComparison.Ordinal);
    }
}
