using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using Xunit;

namespace TalentReservoir.UnitTests;

public sealed class DocumentClassifierTests
{
    private const string Cv = """
        Jane Q. Doe
        Accountant
        Professional Summary
        Ten years in audit and financial reporting for manufacturing firms.
        Work Experience
        Senior Accountant, Example Trading, 2019 – present
        Education
        BSc Accounting, Example University, 2014
        Skills
        IFRS, Excel, SAP
        Languages
        English, Arabic
        """;

    [Fact]
    public void A_cv_with_its_usual_sections_is_a_confident_cv() =>
        Assert.Equal((DocumentType.Cv, true), Pick(DocumentClassifier.Classify(Cv, "jane-doe.pdf")));

    [Theory]
    [InlineData("QUOTATION\nQuote No: 1042\nItem  Qty  Unit Price  Total\nPumps 4 1200 4800\nGrand total 4800\nVAT not included\nPayment terms: 30 days\nBank details: IBAN XX00", "quote-1042.pdf", DocumentType.Business)]
    [InlineData("COMPANY PROFILE\nAbout us\nOur services include calibration and inspection.\nOur clients\nOur projects across the region.", "profile.pdf", DocumentType.Business)]
    [InlineData("CERTIFICATE OF ATTENDANCE\nThis is to certify that Jane Doe has successfully completed the training course on Fire Safety.", "cert.jpg", DocumentType.Supporting)]
    [InlineData("To whom it may concern\nThis letter of recommendation confirms that Jane Doe worked with us as an accountant and we recommend her.", "letter.pdf", DocumentType.Supporting)]
    [InlineData("عرض سعر\nالسادة المحترمين\nنقدم لكم عرض أسعار المواد المطلوبة\nشروط الدفع: نقداً\nفاتورة", "عرض.pdf", DocumentType.Business)]
    [InlineData("إلى من يهمه الأمر\nنشهد بأن السيد المذكور عمل لدينا محاسباً للفترة من ٢٠١٨ إلى ٢٠٢٢ وهذه شهادة بذلك.", "x.pdf", DocumentType.Supporting)]
    [InlineData("الى من يهمه الامر\nنؤيد ان السيد المذكور يعمل لدينا بصفة محاسب.", "scan.pdf", DocumentType.Supporting)]
    [InlineData("بۆ ئەو کەسەی پەیوەندی پێوە هەیە\nئێمە پشتگیری دەکەین کە بەڕێزیان لە کۆمپانیاکەمان کاری کردووە.", "scan.pdf", DocumentType.Supporting)]
    [InlineData("بو ئه‌و که‌سه‌ی په‌یوه‌ندی پێوه‌ هه‌یه‌\nنووسراوی پشتگیری", "scan.pdf", DocumentType.Supporting)]
    [InlineData("TO WHOM IT MAY CONCERN\nWe confirm that the bearer worked with us as a site engineer.", "letter.pdf", DocumentType.Supporting)]
    public void Business_and_supporting_documents_are_recognized(string text, string file, DocumentType expected) =>
        Assert.Equal(expected, DocumentClassifier.Classify(text, file).Type);

    [Fact]
    public void A_photo_without_text_is_never_taken_for_a_cv_with_certainty()
    {
        var guess = DocumentClassifier.Classify("", "IMG_2041.jpg");
        Assert.Equal(DocumentType.Supporting, guess.Type);
        Assert.False(guess.Confident);
        Assert.Equal(DocumentType.Cv, DocumentClassifier.Classify("", "my CV.jpg").Type); // the file name says so; the AI check has no text to overrule it
    }

    [Fact]
    public void Words_match_whole_words_only() =>
        Assert.DoesNotContain(DocumentClassifier.Classify("Private notes about the cvs-pharmacy elevation", null).Signals, s => s.StartsWith("business:", StringComparison.Ordinal));

    [Theory]
    [InlineData("CURRICULUM VITAE\nFull Name: Karwan Omer Ali Hassan Aziz\nAddress: Erbil", "Karwan Omer Ali Hassan Aziz")]
    [InlineData("Personal Information\nEmployee Name:\nDana Ahmed Rashid\nPhone: 0750", "Dana Ahmed Rashid")]
    [InlineData("الاسم الكامل: كاروان عمر علي\nالعنوان: أربيل", "كاروان عمر علي")]
    [InlineData("ناوی تەواو: کاروان عومەر عەلی\nناونیشان: هەولێر", "کاروان عومەر عەلی")]
    [InlineData("Eng. Karwan Omer Ali | Civil Engineer | Erbil\nSummary", "Karwan Omer Ali")]
    [InlineData("KARWAN OMER ALI HASSAN AZIZ – Accountant\nErbil", "KARWAN OMER ALI HASSAN AZIZ")]
    [InlineData("Resume of Dana Rashid\nObjective", "Dana Rashid")]
    public void Names_are_found_labelled_unlabelled_and_before_a_separator(string text, string expected) =>
        Assert.Equal(expected, NameHeuristic.Guess(text));

    [Theory]
    [InlineData("Petroleum Development Oman LLC.\nScope of work")]
    [InlineData("Improving Site Safety Culture\nWorkshop")]
    [InlineData("ALMAS GROUP\nCompany profile")]
    public void Organizations_and_titles_are_not_names(string text) => Assert.Null(NameHeuristic.Guess(text));

    [Theory]
    [InlineData("Karwan Omer", "Karwan Omer")]
    [InlineData("\"KARWAN OMER ALI\"", "KARWAN OMER ALI")]
    [InlineData("HR Department", null)]
    [InlineData("info", null)]
    public void A_sender_display_name_is_used_only_when_it_looks_like_a_name(string value, string? expected) =>
        Assert.Equal(expected, NameHeuristic.AsName(value));

    private static (DocumentType, bool) Pick(DocumentGuess g) => (g.Type, g.Confident);
}
