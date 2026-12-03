using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// Links in system emails. Always built from TALENT_RESERVOIR_PUBLIC_URL, never from the request's Host
/// header (host-header poisoning). Tokens go in the URL fragment, which browsers never send to the
/// server, so they cannot end up in proxy or access logs; the SPA reads it and POSTs it.
/// </summary>
public sealed class LinkBuilder(TalentReservoirSettings settings)
{
    public string Login() => Page("login");
    public string Invite(string token) => Page("accept-invite", ("token", token));
    public string PasswordReset(Guid userId, string token) => Page("reset-password", ("uid", userId.ToString()), ("token", token));
    public string EmailConfirm(Guid userId, string newEmail, string token) =>
        Page("confirm-email", ("uid", userId.ToString()), ("email", newEmail), ("token", token));
    public string LockAccount(Guid userId, string token) => Page("lock-account", ("uid", userId.ToString()), ("token", token));

    private string Page(string path, params (string Key, string Value)[] fragment)
    {
        var url = new Uri(settings.PublicUrl, path).ToString();
        return fragment.Length == 0 ? url
            : url + "#" + string.Join('&', fragment.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
    }
}
