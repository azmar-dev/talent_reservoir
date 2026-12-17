using System.Text;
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

    /// <summary>Admin → System email → Send test email (ADR 0029). No link: it only proves that mail arrives.</summary>
    public static RenderedEmail Test(string orgName)
    {
        var e = (string v) => WebUtility.HtmlEncode(v);
        var intro = $"This is a test email from {ProductInfo.Name} for {orgName}.";
        var body = "System email works: invitations, password resets and security notices will be sent this way.";
        var footer = "You receive this because you clicked \"Send test email\" on Admin → System email.";
        var html = $"""
            <!doctype html><html><body style="font-family:system-ui,sans-serif;line-height:1.5">
            <p>{e(intro)}</p><p>{e(body)}</p>
            <p style="color:#666">{e(footer)}</p>
            </body></html>
            """;
        return new RenderedEmail("test", $"{ProductInfo.Name} test email", $"{intro}\n\n{body}\n\n{footer}\n", html);
    }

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
        "Confirm the change with this link (valid for one hour):",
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

    public static RenderedEmail AccountSetup(string orgName, string link, DateTimeOffset expiresAt) => Build(
        "2fa_reset",
        $"Set up your {ProductInfo.Name} sign-in again",
        $"An administrator of {orgName} reset two-factor sign-in for your account. All sessions were signed out.",
        "Choose a new password and set up your authenticator app with this single-use link:",
        link, $"The link expires on {expiresAt:yyyy-MM-dd HH:mm} UTC. If you did not ask for this, contact your administrator.");

    public static RenderedEmail AuthenticatorChanged(string orgName, string lockLink) => Build(
        "authenticator_changed",
        $"Your {ProductInfo.Name} authenticator app was changed",
        $"Two-factor sign-in for your {orgName} account was moved to a new authenticator app, and other sessions were signed out.",
        "If this wasn't you, lock your account now with this link and contact your administrator:",
        lockLink, "If it was you, no action is needed.");

    /// <summary>A passkey was added to the account (ADR 0021). The passkey's name is the user's own label.</summary>
    public static RenderedEmail PasskeyAdded(string orgName, string passkeyName, string lockLink) => Build(
        "passkey_added",
        $"A passkey was added to your {ProductInfo.Name} account",
        $"A passkey named \"{passkeyName}\" can now sign in to your {orgName} account.",
        "If this wasn't you, lock your account now with this link and contact your administrator:",
        lockLink, "If it was you, no action is needed.");

    public static RenderedEmail PasskeyRemoved(string orgName, string passkeyName, string lockLink) => Build(
        "passkey_removed",
        $"A passkey was removed from your {ProductInfo.Name} account",
        $"The passkey named \"{passkeyName}\" can no longer sign in to your {orgName} account.",
        "If this wasn't you, lock your account now with this link and contact your administrator:",
        lockLink, "If it was you, no action is needed.");

    /// <summary>To the org's Admins when a connected Facebook or LinkedIn page stops accepting posts (doc 07 §3).</summary>
    public static RenderedEmail SocialDisconnected(string orgName, string channel, string link) => Build(
        "social_disconnected",
        $"{channel} posting stopped working in {ProductInfo.Name}",
        $"{ProductInfo.Name} for {orgName} can no longer post to the {channel} page: the connection was refused. Posts for {channel} are now made by hand until it is connected again.",
        "Reconnect the page here:",
        link, "You receive this because you are an administrator.");

    /// <summary>
    /// The daily saved-search digest (ADR 0020): per search, its name (the user's own words), a count and a link. Never
    /// candidate names or other CV data, so the email holds nothing about applicants.
    /// </summary>
    public static RenderedEmail SavedSearchDigest(string orgName, IReadOnlyList<(string Name, int Count, string Link)> searches, string manageLink)
    {
        var total = searches.Sum(x => x.Count);
        var subject = total == 1 ? $"1 new candidate for your saved searches in {ProductInfo.Name}" : $"{total} new candidates for your saved searches in {ProductInfo.Name}";
        var intro = $"Since the last summary, {ProductInfo.Name} for {orgName} received CVs that match your saved searches:";
        var footer = $"You receive this because you turned on alerts for these searches. Turn them off under Saved searches: {manageLink}";
        var e = (string v) => WebUtility.HtmlEncode(v);
        var text = new StringBuilder().Append(intro).Append("\n\n");
        var items = new StringBuilder();
        foreach (var (name, count, link) in searches)
        {
            var what = count == 1 ? "1 new candidate" : $"{count} new candidates";
            text.Append("- ").Append(name).Append(": ").Append(what).Append('\n').Append("  ").Append(link).Append('\n');
            items.Append("<li><a href=\"").Append(e(link)).Append("\">").Append(e(name)).Append("</a>: ").Append(e(what)).Append("</li>");
        }
        text.Append('\n').Append(footer).Append('\n');
        var html = $"""
            <!doctype html><html><body style="font-family:system-ui,sans-serif;line-height:1.5">
            <p>{e(intro)}</p><ul>{items}</ul>
            <p style="color:#666">{e(footer)}</p>
            </body></html>
            """;
        return new RenderedEmail("saved_search_digest", subject, text.ToString(), html);
    }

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
