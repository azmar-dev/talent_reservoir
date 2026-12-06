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

    /// <summary>
    /// Most characters a post may have. LinkedIn's commentary limit is 3,000. Facebook allows far more; 5,000 holds a
    /// whole job (description and requirements) and stays within the AI answer schema and the stored column.
    /// </summary>
    public static int MaxChars(SocialChannel channel) => channel == SocialChannel.LinkedIn ? 3000 : 5000;

    /// <summary>The longest post any channel takes (what an edit may hold before the channel's own check).</summary>
    public static int LongestPost => MaxChars(SocialChannel.Facebook);

    /// <summary>The most the AI may write: room is left for the apply line, which the server adds.</summary>
    public static int TargetChars(SocialChannel channel) => Math.Min(MaxChars(channel) - 600, 4000);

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

    /// <summary>
    /// The whole job as a post, when no AI provider is routed for post writing: who is hiring, the job's facts,
    /// the full description and requirements (as plain text) and the apply line. When the channel's limit is
    /// too small, the description is shortened first and the requirements last; the Job ID and apply line stay.
    /// </summary>
    public static string TemplateText(string lang, string orgName, PostJobFacts job, string applyLine, int maxChars)
    {
        var where = string.IsNullOrWhiteSpace(job.Location) ? "" : lang switch { "ar" => $" في {job.Location}", "ckb" => $" لە {job.Location}", _ => $" in {job.Location}" };
        var lead = lang switch
        {
            "ar" => $"{orgName} تبحث عن {job.Title}{where}.",
            "ckb" => $"{orgName} بەدوای {job.Title}{where} دەگەڕێت.",
            _ => $"{orgName} is hiring: {job.Title}{where}.",
        };
        var l = Labels(lang);
        var facts = new List<string>();
        if (!string.IsNullOrWhiteSpace(job.Department)) facts.Add($"{l.Department}: {job.Department.Trim()}");
        if (job.EmploymentType is { } type) facts.Add($"{l.Type}: {EmploymentTypeLabel(lang, type)}");
        if (job.Seniority is { } level) facts.Add($"{l.Level}: {SeniorityLabel(lang, level)}");
        if (job.ClosesOn is { } closes) facts.Add($"{l.ApplyBy}: {closes:yyyy-MM-dd}");
        var head = lead + (facts.Count > 0 ? "\n" + string.Join("\n", facts) : "");

        var description = PlainText(job.DescriptionMd);
        var requirements = PlainText(job.RequirementsMd);
        string Build(string d, string r) => string.Join("\n\n", new[]
        {
            head,
            d.Length > 0 ? $"{l.About}\n{d}" : "",
            r.Length > 0 ? $"{l.Requirements}\n{r}" : "",
            applyLine,
        }.Where(p => p.Length > 0));

        var text = Build(description, requirements);
        if (text.Length <= maxChars) return text;
        // Too long for the channel: what is left after the fixed parts goes to the requirements first.
        var room = maxChars - Build("", "").Length - l.About.Length - l.Requirements.Length - 8;
        var forRequirements = Math.Min(requirements.Length, Math.Max(room / 2, room - description.Length));
        var forDescription = Math.Max(0, room - forRequirements);
        return Build(Shorten(description, forDescription), Shorten(requirements, forRequirements));
    }

    /// <summary>Markdown as plain text for a post (social sites do not render it): bullets become "•", marks go.</summary>
    public static string PlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line =>
        {
            var t = line.TrimEnd();
            t = HeadingMark().Replace(t, "");
            t = BulletMark().Replace(t, "$1• ");
            t = LinkMark().Replace(t, "$1 ($2)");
            return EmphasisMark().Replace(t, "");
        });
        return BlankLines().Replace(string.Join("\n", lines), "\n\n").Trim();
    }

    /// <summary>Cuts text to at most <paramref name="max"/> characters at a line or word end, marking the cut with "…".</summary>
    public static string Shorten(string text, int max)
    {
        if (text.Length <= max) return text;
        if (max < 20) return "";
        var cut = text[..(max - 1)];
        var end = cut.LastIndexOf('\n');
        if (end < max / 2) end = cut.LastIndexOf(' ');
        return (end > max / 2 ? cut[..end] : cut).TrimEnd() + "…";
    }

    private static (string About, string Requirements, string Department, string Type, string Level, string ApplyBy) Labels(string lang) => lang switch
    {
        "ar" => ("عن الوظيفة:", "المتطلبات:", "القسم", "نوع العمل", "المستوى", "آخر موعد للتقديم"),
        "ckb" => ("دەربارەی کارەکە:", "پێداویستییەکان:", "بەش", "جۆری کار", "ئاست", "دوا وادەی پێشکەشکردن"),
        _ => ("About the role:", "Requirements:", "Department", "Employment type", "Level", "Apply by"),
    };

    /// <summary>The seniority level, in the post's language.</summary>
    public static string SeniorityLabel(string lang, Jobs.Seniority level) => (lang, level) switch
    {
        ("ar", Jobs.Seniority.Intern) => "متدرب",
        ("ar", Jobs.Seniority.Junior) => "مبتدئ",
        ("ar", Jobs.Seniority.Mid) => "متوسط الخبرة",
        ("ar", Jobs.Seniority.Senior) => "خبير",
        ("ar", Jobs.Seniority.Lead) => "قائد فريق",
        ("ar", Jobs.Seniority.Manager) => "مدير",
        ("ar", Jobs.Seniority.Director) => "مدير إدارة",
        ("ar", Jobs.Seniority.Executive) => "إدارة عليا",
        ("ckb", Jobs.Seniority.Intern) => "ڕاهێنراو",
        ("ckb", Jobs.Seniority.Junior) => "سەرەتایی",
        ("ckb", Jobs.Seniority.Mid) => "مامناوەند",
        ("ckb", Jobs.Seniority.Senior) => "باڵا",
        ("ckb", Jobs.Seniority.Lead) => "سەرپەرشتیار",
        ("ckb", Jobs.Seniority.Manager) => "بەڕێوەبەر",
        ("ckb", Jobs.Seniority.Director) => "بەڕێوەبەری گشتی",
        ("ckb", Jobs.Seniority.Executive) => "بەڕێوەبەرایەتی باڵا",
        (_, Jobs.Seniority.Mid) => "Mid-level",
        _ => level.ToString(),
    };

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+")]
    private static partial Regex HeadingMark();
    [GeneratedRegex(@"^(\s*)[-*+]\s+")]
    private static partial Regex BulletMark();
    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^)\s]+)\)")]
    private static partial Regex LinkMark();
    [GeneratedRegex(@"\*\*|__|`")]
    private static partial Regex EmphasisMark();
    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLines();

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

/// <summary>The job's facts a post is written from.</summary>
public sealed record PostJobFacts(string Title, string? Location, string? Department, Jobs.EmploymentType? EmploymentType, Jobs.Seniority? Seniority,
    DateOnly? ClosesOn, string? DescriptionMd, string? RequirementsMd);
