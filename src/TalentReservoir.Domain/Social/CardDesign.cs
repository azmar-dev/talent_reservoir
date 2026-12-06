using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalentReservoir.Domain.Social;

/// <summary>
/// How job post images look (user request 2026-12-06, ADR 0025): one of the built-in layouts, its size, colours,
/// the wording per language, up to three highlights with icons, and which parts show. Kept in organizations.settings;
/// unset values fall back to the organization's branding and the product's wording (rule 15: nothing names an
/// organization here). The job title and Job ID are always on the card.
/// </summary>
public sealed record CardDesign
{
    public const int MaxHighlights = 3;
    public const int MaxHeadline = 60;
    public const int MaxTagline = 160;
    public const int MaxButton = 30;
    public const int MaxHighlightLabel = 40;

    public static readonly IReadOnlyList<string> Layouts = ["classic", "banner", "minimal", "split"];
    public static readonly IReadOnlyList<string> Sizes = ["landscape", "square", "portrait"];

    /// <summary>Icons bundled with the extractor (Lucide, ISC): the names it can draw.</summary>
    public static readonly IReadOnlyList<string> Icons =
    [
        "target", "trending-up", "users", "heart", "star", "clock", "globe", "briefcase", "graduation-cap", "shield-check", "house",
        "rocket", "award", "lightbulb", "handshake", "wallet", "sparkles", "calendar", "map-pin",
    ];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The same JSON shape as in organizations.settings.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static CardDesign FromJson(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new CardDesign() : JsonSerializer.Deserialize<CardDesign>(json, Json) ?? new CardDesign();

    public string Layout { get; init; } = "classic";
    public string Size { get; init; } = "landscape";

    /// <summary>Use the organization's branding colours; otherwise <see cref="Primary"/> and <see cref="Accent"/>.</summary>
    public bool UseBrandColors { get; init; } = true;
    public string? Primary { get; init; }
    public string? Accent { get; init; }

    public bool ShowLogo { get; init; } = true;
    public bool ShowOrgName { get; init; } = true;
    public bool ShowDetails { get; init; } = true;
    public bool ShowTagline { get; init; } = true;
    public bool ShowHighlights { get; init; } = true;
    public bool ShowApply { get; init; } = true;

    /// <summary>Wording per language ("en", "ar", "ckb"); a missing or empty value uses the built-in wording.</summary>
    public IReadOnlyDictionary<string, CardWords> Words { get; init; } = new Dictionary<string, CardWords>();

    /// <summary>Up to three; null means the built-in three. An empty list shows none.</summary>
    public IReadOnlyList<CardHighlight>? Highlights { get; init; }

    /// <summary>Pixel size: "landscape" is the channel's own link-image size.</summary>
    public (int Width, int Height) PixelSize(SocialChannel channel) => Size switch
    {
        "square" => (1080, 1080),
        "portrait" => (1080, 1350),
        _ => PostRules.CardSize(channel),
    };

    /// <summary>The headline, tagline and button for a language: the organization's wording, else the built-in one.</summary>
    public CardWords WordsFor(string lang)
    {
        var own = Words.TryGetValue(lang, out var w) ? w : null;
        var builtIn = CardWords.Default(lang, Layout);
        return new CardWords
        {
            Headline = Pick(own?.Headline, builtIn.Headline),
            Tagline = Pick(own?.Tagline, builtIn.Tagline),
            Button = Pick(own?.Button, builtIn.Button),
        };
    }

    /// <summary>The highlights to draw in a language: icon and label (a missing label uses the English one, then none).</summary>
    public IReadOnlyList<(string Icon, string Label)> HighlightsFor(string lang) =>
        [.. (Highlights ?? CardHighlight.Defaults).Take(MaxHighlights)
            .Select(h => (h.Icon, Label: Pick(h.Labels.GetValueOrDefault(lang), h.Labels.GetValueOrDefault("en") ?? "")))
            .Where(h => h.Label.Length > 0)];

    private static string Pick(string? own, string? builtIn) => string.IsNullOrWhiteSpace(own) ? builtIn ?? "" : own.Trim();

    public void Validate(Dictionary<string, string> errors, string prefix = "socialCard")
    {
        if (!Layouts.Contains(Layout)) errors[$"{prefix}.layout"] = "Unknown layout.";
        if (!Sizes.Contains(Size)) errors[$"{prefix}.size"] = "Unknown size.";
        foreach (var (name, value) in new[] { ("primary", Primary), ("accent", Accent) })
            if (value is not null && !Organizations.OrgSettings.HexColor().IsMatch(value)) errors[$"{prefix}.{name}"] = "A colour like #1A2B3C.";
        if (!UseBrandColors && Primary is null) errors[$"{prefix}.primary"] = "Choose a main colour, or use the brand colours.";
        // An explicit JSON null replaces the defaults (review L3): refuse it as a value instead of failing on it.
        if (Words is null) { errors[$"{prefix}.words"] = "Wording must be an object (it may be empty)."; return; }
        foreach (var (lang, w) in Words)
        {
            if (w is null) { errors[$"{prefix}.words.{lang}"] = "Wording must be an object."; continue; }
            if (!PostRules.IsLanguage(lang)) { errors[$"{prefix}.words"] = "Unknown language."; continue; }
            Text(errors, $"{prefix}.words.{lang}.headline", w.Headline, MaxHeadline);
            Text(errors, $"{prefix}.words.{lang}.tagline", w.Tagline, MaxTagline);
            Text(errors, $"{prefix}.words.{lang}.button", w.Button, MaxButton);
        }
        if (Highlights is { } hs)
        {
            if (hs.Count > MaxHighlights) errors[$"{prefix}.highlights"] = $"At most {MaxHighlights} highlights.";
            for (var i = 0; i < hs.Count; i++)
            {
                if (hs[i] is null || hs[i].Labels is null) { errors[$"{prefix}.highlights.{i}"] = "A highlight needs an icon and words."; continue; }
                if (!Icons.Contains(hs[i].Icon)) errors[$"{prefix}.highlights.{i}.icon"] = "Unknown icon.";
                foreach (var (lang, label) in hs[i].Labels)
                {
                    if (!PostRules.IsLanguage(lang)) errors[$"{prefix}.highlights.{i}.labels"] = "Unknown language.";
                    else Text(errors, $"{prefix}.highlights.{i}.labels.{lang}", label, MaxHighlightLabel);
                }
            }
        }
    }

    private static void Text(Dictionary<string, string> errors, string key, string? value, int max)
    {
        if (value is null) return;
        if (value.Length > max) errors[key] = $"At most {max} characters.";
        else if (value.Any(char.IsControl)) errors[key] = "One line, no line breaks.";
        // Invisible format characters (direction overrides, zero-width spaces) could make a public image read differently
        // from the form (review L2). The image takes its direction from the post's language instead.
        else if (value.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) errors[key] = "Remove the invisible formatting characters (they may have come with pasted text).";
    }
}

/// <summary>The card's own words in one language.</summary>
public sealed record CardWords
{
    public string? Headline { get; init; }
    public string? Tagline { get; init; }
    public string? Button { get; init; }

    /// <summary>The built-in wording. The bold banner shouts; the others say it plainly.</summary>
    public static CardWords Default(string lang, string layout)
    {
        var loud = layout == "banner";
        return lang switch
        {
            "ar" => new CardWords
            {
                Headline = loud ? "نحن نوظّف الآن!" : "نحن نوظّف",
                Tagline = "انضم إلى فريقنا! نبحث عن أشخاص موهوبين ومتحمسين للنمو معنا.",
                Button = "قدّم الآن",
            },
            "ckb" => new CardWords
            {
                Headline = loud ? "ئێستا کارمەند دادەمەزرێنین!" : "کارمەند دادەمەزرێنین",
                Tagline = "ببە بە بەشێک لە تیمەکەمان! بەدوای کەسانی بەهرەمەند و بەپەرۆشدا دەگەڕێین بۆ ئەوەی پێکەوە گەشە بکەین.",
                Button = "ئێستا پێشکەش بکە",
            },
            _ => new CardWords
            {
                Headline = loud ? "We're hiring now!" : "We're hiring",
                Tagline = "Join our team! We're looking for talented and motivated people to grow with us.",
                Button = "Apply now",
            },
        };
    }
}

/// <summary>One highlight: an icon from <see cref="CardDesign.Icons"/> and its label per language.</summary>
public sealed record CardHighlight
{
    public string Icon { get; init; } = "star";
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    public static readonly IReadOnlyList<CardHighlight> Defaults =
    [
        new() { Icon = "target", Labels = new Dictionary<string, string> { ["en"] = "Meaningful work", ["ar"] = "عمل ذو معنى", ["ckb"] = "کاری بەمانا" } },
        new() { Icon = "trending-up", Labels = new Dictionary<string, string> { ["en"] = "Growth opportunities", ["ar"] = "فرص للتطور", ["ckb"] = "دەرفەتی گەشەکردن" } },
        new() { Icon = "users", Labels = new Dictionary<string, string> { ["en"] = "Great team culture", ["ar"] = "روح فريق رائعة", ["ckb"] = "کەشێکی تیمی نایاب" } },
    ];
}
