namespace TalentReservoir.Domain.Files;

/// <summary>The local first guess at a document's type, with whether it is a clear case and which signals decided.</summary>
public sealed record DocumentGuess(DocumentType Type, bool Confident, IReadOnlyList<string> Signals);

/// <summary>
/// Local rules for "is this a CV?" (ADR 0027): section headings and typical phrases in English, Arabic and Sorani,
/// and hints in the file name. A quick AI check confirms or overrides the guess when a provider is set up; without
/// one, this guess stands. No file is opened here: it reads the text the extractor produced.
/// </summary>
public static class DocumentClassifier
{
    /// <summary>Only the start is read: headings and the nature of a document show early.</summary>
    public const int ReadChars = 8000;

    private static readonly string[] CvWords =
    [
        "curriculum vitae", "resume", "résumé", "work experience", "professional experience", "employment history", "work history",
        "career objective", "professional summary", "personal information", "personal details", "education", "qualifications",
        "skills", "languages", "references", "date of birth", "nationality", "marital status", "academic background", "career history",
        "السيرة الذاتية", "سيرة ذاتية", "الخبرات", "الخبرة العملية", "المؤهلات", "المهارات", "التحصيل الدراسي", "المؤهل العلمي", "اللغات",
        "المعلومات الشخصية", "ژیاننامە", "ژیاننامه", "ئەزموونی کار", "ئەزموون", "شارەزایی", "خوێندن", "زمانەکان", "زانیاری کەسی",
    ];

    private static readonly string[] SupportingWords =
    [
        "certificate", "this is to certify", "hereby certify", "has successfully completed", "successfully completed", "certificate of",
        "to whom it may concern", "letter of recommendation", "recommendation letter", "reference letter", "experience letter",
        "cover letter", "dear hiring manager", "transcript", "diploma", "passport", "identity card", "national id", "certificate of attendance",
        "in recognition of", "awarded to", "training course", "to whom it concerns", "whom it may concern",
        "شهادة", "نشهد", "يشهد", "تشهد", "إلى من يهمه الأمر", "لمن يهمه الأمر", "إلى كل من يهمه الأمر", "تأييد", "كتاب تأييد", "تزكية", "توصية",
        "رسالة توصية", "شهادة خبرة", "جواز سفر", "البطاقة الوطنية", "هوية الأحوال المدنية",
        "بڕوانامە", "ڕاسپاردە", "پشتگیرینامە", "نووسراوی پشتگیری", "بۆ ئەوەی پەیوەندی پێوە هەیە", "بۆ ئەو کەسەی پەیوەندی پێوە هەیە",
        "بۆ ئەوانەی پەیوەندییان پێوە هەیە", "بۆ هەر لایەنێکی پەیوەندیدار", "بۆ هەموو لایەنێکی پەیوەندیدار", "پشتگیری دەکەین", "ناسنامە", "پاسپۆرت",
    ];

    private static readonly string[] BusinessWords =
    [
        "quotation", "quote no", "request for quotation", "rfq", "invoice", "proforma", "pro forma", "purchase order", "unit price",
        "total amount", "grand total", "vat", "company profile", "our services", "our clients", "our products", "our projects",
        "terms and conditions", "payment terms", "bank details", "iban", "price list", "catalogue", "catalog", "brochure", "tender",
        "عرض سعر", "عرض أسعار", "فاتورة", "الملف التعريفي", "خدماتنا", "عملاؤنا", "منتجاتنا", "شروط الدفع", "قائمة الأسعار",
        "نرخنامە", "پسوولە", "پرۆفایلی کۆمپانیا", "خزمەتگوزارییەکانمان",
    ];

    private static readonly string[] CvNameHints = ["cv", "resume", "résumé", "curriculum", "vitae", "سيرة", "ژیاننامە", "ژیاننامه"];
    private static readonly string[] SupportingNameHints =
        ["certificate", "cert", "letter", "passport", "diploma", "transcript", "recommendation", "reference", "id card", "شهادة", "بڕوانامە"];
    private static readonly string[] BusinessNameHints = ["quotation", "quote", "invoice", "profile", "catalog", "brochure", "offer", "proposal", "عرض"];

    public static DocumentGuess Classify(string? text, string? fileName)
    {
        var body = (text ?? "").Length > ReadChars ? text![..ReadChars] : text ?? "";
        var lower = Fold(body);
        var name = Fold(fileName ?? "");
        var signals = new List<string>();
        int Score(string[] words, string[] hints, string tag)
        {
            var hits = words.Where(w => Contains(lower, Fold(w))).ToList();
            var named = hints.Any(h => Contains(name, Fold(h)));
            signals.AddRange(hits.Take(4).Select(h => $"{tag}:{h}"));
            if (named) signals.Add($"{tag}:file name");
            return hits.Count + (named ? 2 : 0);
        }
        var cv = Score(CvWords, CvNameHints, "cv");
        var supporting = Score(SupportingWords, SupportingNameHints, "supporting");
        var business = Score(BusinessWords, BusinessNameHints, "business");

        if (body.Trim().Length < 50)
        {
            // Nothing readable (a photo, a scan OCR could not read): nothing to build a candidate from.
            var type = business > supporting ? DocumentType.Business : cv > 0 && supporting == 0 ? DocumentType.Cv : DocumentType.Supporting;
            return new DocumentGuess(type, false, [.. signals.Append("little text")]);
        }
        var other = Math.Max(supporting, business);
        var otherType = business > supporting ? DocumentType.Business : DocumentType.Supporting;
        if (cv >= 3 && cv > other) return new DocumentGuess(DocumentType.Cv, cv >= 4 && other <= 1, signals);
        if (other >= 2 && other >= cv) return new DocumentGuess(otherType, other >= 3 && cv <= 1, signals);
        if (cv >= 2 && cv >= other) return new DocumentGuess(DocumentType.Cv, false, signals);
        if (other >= 1) return new DocumentGuess(otherType, false, signals);
        // No signal either way: a longer text is more likely a CV in an unusual layout; the AI check decides.
        return new DocumentGuess(body.Length >= 1500 ? DocumentType.Cv : DocumentType.Supporting, false, signals);
    }

    /// <summary>
    /// Lower case, and the spellings that vary in Arabic and Sorani text made one: hamza forms of alef, alef maqsura,
    /// Arabic/Persian kaf and yeh, heh/ae, taa marbuta, tatweel and diacritics. "إلى من يهمه الأمر" then also matches
    /// "الى من يهمه الامر"; "ئەوەی" also "ئەوه‌ی".
    /// </summary>
    public static string Fold(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant())
        {
            switch (c)
            {
                case 'أ' or 'إ' or 'آ' or 'ٱ': sb.Append('ا'); break;
                case 'ى' or 'ی' or 'ێ': sb.Append('ي'); break;
                case 'ک': sb.Append('ك'); break;
                case 'ە' or 'ة' or 'ھ': sb.Append('ه'); break;
                case 'ڕ': sb.Append('ر'); break;
                case 'ۆ': sb.Append('و'); break;
                case '\u0640' or '\u200C' or '\u200D': break; // tatweel, zero-width joiners
                default:
                    if (c is >= '\u064B' and <= '\u065F' || c == '\u0670') break; // harakat
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Whole-word (or whole-phrase) match, so "cv" does not match inside "cvs-pharmacy" and "vat" not inside "private".</summary>
    private static bool Contains(string haystack, string needle)
    {
        var start = 0;
        while (start <= haystack.Length - needle.Length)
        {
            var i = haystack.IndexOf(needle, start, StringComparison.Ordinal);
            if (i < 0) return false;
            var before = i == 0 || !char.IsLetterOrDigit(haystack[i - 1]);
            var end = i + needle.Length;
            var after = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (before && after) return true;
            start = i + 1;
        }
        return false;
    }
}
