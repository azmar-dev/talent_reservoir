using System.Net;
using TalentReservoir.Domain;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// System email texts. Every variable is HTML-encoded in the HTML part. The organization name comes from
/// org settings, the product name from <see cref="ProductInfo"/> (CLAUDE.md rule 15).
/// </summary>
public static class EmailTemplates
{
    public static RenderedEmail Invite(string orgName, string link, DateTimeOffset expiresAt) => Build(
        "invite",
        $"You're invited to {orgName} on {ProductInfo.Name}",
        $"You have been invited to {ProductInfo.Name} for {orgName}.",
        "Set your password and set up two-factor sign-in with this single-use link:",
        link, $"The link expires on {expiresAt:yyyy-MM-dd HH:mm} UTC. If you did not expect this, ignore this email.");

    public static RenderedEmail PasswordReset(string orgName, string link) => Build(
        "password_reset",
        $"Reset your {ProductInfo.Name} password",
        $"Someone asked to reset the password of your {orgName} account.",
        "Use this single-use link within one hour. You will also need your authenticator app or a recovery code:",
        link, "If this wasn't you, ignore this email: your password stays the same.");

    public static RenderedEmail EmailChangeConfirm(string orgName, string link) => Build(
        "email_change_confirm",
        $"Confirm your new {ProductInfo.Name} email address",
        $"You asked to use this address for your {orgName} account.",
        "Confirm the change with this link (valid for 24 hours):",
        link, "If this wasn't you, ignore this email.");

    public static RenderedEmail EmailChangeNotice(string orgName, string newEmail, string lockLink) => Build(
        "email_change_notice",
        $"Your {ProductInfo.Name} email address is being changed",
        $"A change of your {orgName} account's email address to {newEmail} was requested.",
        "If this wasn't you, lock your account now with this link and contact your administrator:",
        lockLink, "If it was you, no action is needed.");

    public static RenderedEmail PasswordChanged(string orgName, string lockLink) => Build(
        "password_changed",
        $"Your {ProductInfo.Name} password was changed",
        $"The password of your {orgName} account was just changed, and other sessions were signed out.",
        "If this wasn't you, lock your account now with this link and contact your administrator:",
        lockLink, "If it was you, no action is needed.");

    public static RenderedEmail TwoFactorResetByAdmin(string orgName, string loginLink) => Build(
        "2fa_reset",
        $"Your {ProductInfo.Name} two-factor sign-in was reset",
        $"An administrator of {orgName} reset two-factor sign-in for your account. All sessions were signed out.",
        "Sign in with your password and set up your authenticator app again:",
        loginLink, "If you did not ask for this, contact your administrator.");

    private static RenderedEmail Build(string kind, string subject, string intro, string action, string link, string footer)
    {
        var text = $"{intro}\n\n{action}\n{link}\n\n{footer}\n";
        var e = (string s) => WebUtility.HtmlEncode(s);
        var html = $"""
            <!doctype html><html><body style="font-family:system-ui,sans-serif;line-height:1.5">
            <p>{e(intro)}</p><p>{e(action)}</p>
            <p><a href="{e(link)}">{e(link)}</a></p>
            <p style="color:#666">{e(footer)}</p>
            </body></html>
            """;
        return new RenderedEmail(kind, subject, text, html);
    }
}
