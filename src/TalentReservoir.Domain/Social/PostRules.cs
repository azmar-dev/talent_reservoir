using System.Text;
using System.Text.RegularExpressions;

namespace TalentReservoir.Domain.Social;

/// <summary>
/// Rules for job posts (doc 07 §2, ADR 0017): languages, length limits, the Job ID requirement, the apply line,
/// texts used without AI, and the addresses allowed for pages and manually made posts. Organization details come
/// from the caller (org settings, rule 15); nothing here names an organization.
/// </summary>
public static partial class PostRules
{
    /// <summary>English, Arabic and Kurdish (Sorani, "ckb").</summary>
    public static readonly IReadOnlyList<string> Languages = ["en", "ar", "ckb"];

    /// <summary>The placeholder the AI writes where the apply line goes; the server puts the real line there.</summary>
    public const string ApplyPlaceholder = "{{APPLY}}";

    public static bool IsLanguage(string? lang) => lang is not null && Languages.Contains(lang);

    public static bool IsRightToLeft(string lang) => lang is "ar" or "ckb";

    /// <summary>Most characters a post may have. LinkedIn's commentary limit is 3,000; Facebook allows more, but job posts stay short.</summary>
    public static int MaxChars(SocialChannel channel) => channel == SocialChannel.LinkedIn ? 3000 : 2000;

    /// <summary>The length the AI aims for, leaving room for edits.</summary>
    public static int TargetChars(SocialChannel channel) => channel == SocialChannel.LinkedIn ? 1300 : 1000;

    /// <summary>Card sizes (doc 07 §2).</summary>
    public static (int Width, int Height) CardSize(SocialChannel channel) => channel == SocialChannel.LinkedIn ? (1200, 627) : (1200, 630);

    /// <summary>The Job ID must appear exactly (case aside). It is what files a CV under the job, so a post without it is blocked.</summary>
    public static bool ContainsJobCode(string? text, string jobCode) =>
        !string.IsNullOrEmpty(text) && text.Contains(jobCode, StringComparison.OrdinalIgnoreCase);

    /// <summary>Null when the text may be published; otherwise why not (shown to the person).</summary>
    public static string? CheckPublishable(string? text, string jobCode, SocialChannel channel)
    {
        if (string.IsNullOrWhiteSpace(text)) return "The post has no text.";
        if (text.Contains(ApplyPlaceholder, StringComparison.Ordinal)) return "The post still contains the apply placeholder.";
        if (!ContainsJobCode(text, jobCode)) return $"The post must contain the Job ID {jobCode}, so applications are filed under this job.";
        if (text.Length > MaxChars(channel)) return $"The post is longer than {MaxChars(channel)} characters.";
        return null;
    }

    /// <summary>How to apply, in the post's language. Without a careers email it only names the subject.</summary>
    public static string ApplyLine(string lang, string? careersEmail, string jobCode, string title)
    {
        var subject = $"{jobCode} – {title}";
        return (lang, string.IsNullOrWhiteSpace(careersEmail)) switch
        {
            ("ar", false) => $"للتقديم: أرسل سيرتك الذاتية إلى {careersEmail} واكتب في عنوان الرسالة: {subject}",
            ("ar", true) => $"للتقديم: أرسل سيرتك الذاتية واكتب في عنوان الرسالة: {subject}",
            ("ckb", false) => $"بۆ پێشکەشکردن: سیڤییەکەت بنێرە بۆ {careersEmail} و لە بابەتی نامەکەدا بنووسە: {subject}",
            ("ckb", true) => $"بۆ پێشکەشکردن: سیڤییەکەت بنێرە و لە بابەتی نامەکەدا بنووسە: {subject}",
            (_, false) => $"To apply, email your CV to {careersEmail} with the subject: {subject}",
            _ => $"To apply, send your CV with the subject: {subject}",
        };
    }

    /// <summary>Puts the apply line where the AI left the placeholder, or at the end when it did not.</summary>
    public static string InsertApplyLine(string text, string applyLine)
    {
        text = text.Trim();
        return text.Contains(ApplyPlaceholder, StringComparison.Ordinal)
            ? text.Replace(ApplyPlaceholder, applyLine, StringComparison.Ordinal)
            : text + "\n\n" + applyLine;
    }

    /// <summary>The opening text when no AI provider is routed for post writing.</summary>
    public static string TemplateText(string lang, string orgName, string title, string? location, string applyLine)
    {
        var where = string.IsNullOrWhiteSpace(location) ? "" : lang switch { "ar" => $" في {location}", "ckb" => $" لە {location}", _ => $" in {location}" };
        var lead = lang switch
        {
            "ar" => $"{orgName} تبحث عن {title}{where}.",
            "ckb" => $"{orgName} بەدوای {title}{where} دەگەڕێت.",
            _ => $"{orgName} is hiring: {title}{where}.",
        };
        return lead + "\n\n" + applyLine;
    }

    /// <summary>The optional "position filled" update (doc 07 §2). It names the Job ID too, so it passes the same check.</summary>
    public static string FilledText(string lang, string title, string jobCode) => lang switch
    {
        "ar" => $"تم شغل وظيفة {title} ({jobCode}). شكرًا لكل من تقدّم.",
        "ckb" => $"پۆستی {title} ({jobCode}) پڕکرایەوە. سوپاس بۆ هەموو ئەوانەی پێشکەشیان کرد.",
        _ => $"The {title} position ({jobCode}) has been filled. Thank you to everyone who applied.",
    };

    /// <summary>Words on the card image, per language.</summary>
    public static (string Hiring, string JobId, string Apply) CardLabels(string lang) => lang switch
    {
        "ar" => ("نحن نوظّف", "رقم الوظيفة", "للتقديم"),
        "ckb" => ("کارمەند دادەمەزرێنین", "ژمارەی کار", "پێشکەشکردن"),
        _ => ("We're hiring", "Job ID", "Apply"),
    };

    /// <summary>The employment type on the card, in the post's language.</summary>
    public static string EmploymentTypeLabel(string lang, Jobs.EmploymentType type) => (lang, type) switch
    {
        ("ar", Jobs.EmploymentType.FullTime) => "دوام كامل",
        ("ar", Jobs.EmploymentType.PartTime) => "دوام جزئي",
        ("ar", Jobs.EmploymentType.Contract) => "عقد",
        ("ar", Jobs.EmploymentType.Temporary) => "مؤقت",
        ("ar", Jobs.EmploymentType.Internship) => "تدريب",
        ("ckb", Jobs.EmploymentType.FullTime) => "کاتی تەواو",
        ("ckb", Jobs.EmploymentType.PartTime) => "کاتی بەشێک",
        ("ckb", Jobs.EmploymentType.Contract) => "گرێبەست",
        ("ckb", Jobs.EmploymentType.Temporary) => "کاتی",
        ("ckb", Jobs.EmploymentType.Internship) => "ڕاهێنان",
        (_, Jobs.EmploymentType.FullTime) => "Full time",
        (_, Jobs.EmploymentType.PartTime) => "Part time",
        (_, Jobs.EmploymentType.Contract) => "Contract",
        (_, Jobs.EmploymentType.Temporary) => "Temporary",
        _ => "Internship",
    };

    public static string LanguageName(string lang) => lang switch { "ar" => "Arabic", "ckb" => "Kurdish (Sorani, Arabic script)", _ => "English" };

    /// <summary>A Page address or a manually made post's address: https on the channel's own domain only.</summary>
    public static bool IsChannelUrl(SocialChannel channel, string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > SocialAccount.MaxUrlLength) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || !uri.IsDefaultPort) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        string[] domains = channel == SocialChannel.Facebook ? ["facebook.com", "fb.com"] : ["linkedin.com"];
        return domains.Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal));
    }

    /// <summary>
    /// LinkedIn's "little text" format gives these characters a meaning (mentions, hashtags, formatting), so plain
    /// text must escape them with a backslash or the post is cut or rejected. A "#word" at the start of a word
    /// becomes LinkedIn's hashtag template, so hashtags stay hashtags.
    /// </summary>
    public static string EscapeLinkedInCommentary(string text)
    {
        var sb = new StringBuilder(text.Length + 32);
        var last = 0;
        foreach (Match m in Hashtag().Matches(text))
        {
            AppendEscaped(sb, text.AsSpan(last, m.Index - last));
            sb.Append("{hashtag|\\#|");
            AppendEscaped(sb, m.Groups[1].ValueSpan);
            sb.Append('}');
            last = m.Index + m.Length;
        }
        AppendEscaped(sb, text.AsSpan(last));
        return sb.ToString();
    }

    private static void AppendEscaped(StringBuilder sb, ReadOnlySpan<char> text)
    {
        const string reserved = "\\|{}@[]()<>#*_~";
        foreach (var c in text)
        {
            if (reserved.Contains(c, StringComparison.Ordinal)) sb.Append('\\');
            sb.Append(c);
        }
    }

    [GeneratedRegex(@"(?<!\S)#([\p{L}\p{N}_]{1,100})", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Hashtag();
}
