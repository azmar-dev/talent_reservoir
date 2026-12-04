using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Candidates;

/// <summary>
/// Normalized identities for matching (doc 03 §5.4). Phones are normalized to E.164 with libphonenumber in
/// Infrastructure; the rest is here.
/// </summary>
public static partial class IdentityNormalizer
{
    private static readonly HashSet<string> GmailDomains = new(StringComparer.Ordinal) { "gmail.com", "googlemail.com" };

    /// <summary>Lowercase; for Gmail addresses the "+tag" is dropped. Null when it is not a plausible address.</summary>
    public static string? Email(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var value = email.Trim().Trim('.', ',', ';', ':', '<', '>', '(', ')', '[', ']', '"', '\'').ToLowerInvariant();
        if (value.StartsWith("mailto:", StringComparison.Ordinal)) value = value[7..];
        if (value.Length > CandidateIdentifier.MaxValueLength || !EmailShape().IsMatch(value)) return null;
        var at = value.LastIndexOf('@');
        var (local, domain) = (value[..at], value[(at + 1)..]);
        if (domain == "googlemail.com") domain = "gmail.com";
        if (GmailDomains.Contains(domain) && local.IndexOf('+') is var plus and > 0) local = local[..plus];
        return $"{local}@{domain}";
    }

    /// <summary>"linkedin.com/in/&lt;slug&gt;", lowercase, decoded, without query or trailing parts.</summary>
    public static string? LinkedIn(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = LinkedInPath().Match(url);
        if (!m.Success) return null;
        var slug = Uri.UnescapeDataString(m.Groups["slug"].Value).ToLowerInvariant().TrimEnd('-');
        return slug.Length is >= 3 and <= 100 ? $"linkedin.com/in/{slug}" : null;
    }

    private static readonly HashSet<string> GithubReserved = new(StringComparer.Ordinal)
    {
        "about", "features", "pricing", "login", "join", "orgs", "topics", "explore", "marketplace", "settings", "sponsors", "apps", "site",
    };

    /// <summary>"github.com/&lt;user&gt;", lowercase.</summary>
    public static string? Github(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = GithubPath().Match(url);
        if (!m.Success) return null;
        var user = m.Groups["user"].Value.ToLowerInvariant();
        return GithubReserved.Contains(user) ? null : $"github.com/{user}";
    }

    [GeneratedRegex(@"^[a-z0-9.!#$%&'*+/=?^_`{|}~-]{1,64}@(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,24}$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex EmailShape();

    [GeneratedRegex(@"linkedin\.com/in/(?<slug>[\p{L}\p{N}%_-]{2,120})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex LinkedInPath();

    [GeneratedRegex(@"github\.com/(?<user>[a-z0-9](?:[a-z0-9-]{0,38}))(?![a-z0-9-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex GithubPath();
}
