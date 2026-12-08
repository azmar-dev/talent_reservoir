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

    private const string FuelSpec =
        "SUPPLEMENTAL QUALITY ASSURANCE PROVISION (SQAP)\nDocument no: 1234.56-789\nRevision: B1\n" +
        "(a) PRODUCT REQUIREMENTS: Product shall conform to the latest revision of commercial specification EN 590.\n" +
        "(1) APPEARANCE: Product shall be visually free of undissolved water, sediment, and suspended matter.\n" +
        "(b) The latest revision of the following additional tests shall be performed, and results reported.\n" +
        "(c) WATER CONTENT: In addition to the EN 590 requirement, samples shall be taken at delivery. ";

    [Fact]
    public void A_specification_with_a_quotation_subject_is_business()
    {
        var text = FuelSpec + string.Concat(Enumerable.Repeat("Density, flash point and distillation are measured per batch. ", 30));
        Assert.Equal(DocumentType.Business, DocumentClassifier.Classify(text, "SQAP.pdf", "Request for Quotation – Bulk Fuel Supply and Delivery").Type);
        Assert.Equal(DocumentType.Business, DocumentClassifier.Classify(text, "SQAP.pdf").Type); // "shall" alone says so too
    }

    [Fact]
    public void An_engineers_cv_that_mentions_suppliers_and_specifications_stays_a_cv()
    {
        var text = "Work experience\nProcurement engineer: prepared specifications for suppliers and reviewed contractor offers.\n" +
                   "Education\nBSc Mechanical Engineering\nSkills\nAutoCAD, negotiation\n" + new string('x', 1600);
        Assert.Equal(DocumentType.Cv, DocumentClassifier.Classify(text, "cv.pdf", "Application for the procurement position").Type);
    }

    [Fact]
    public void The_subject_tips_a_text_with_no_headings()
    {
        var text = string.Concat(Enumerable.Repeat("Worked with many teams on many tasks over many years. ", 40));
        Assert.Equal(DocumentType.Cv, DocumentClassifier.Classify(text, "scan.pdf", "C.V").Type);
        Assert.Equal(DocumentType.Business, DocumentClassifier.Classify(text, "scan.pdf", "Price offer for office supplies").Type);
    }

    [Theory]
    // A design CV: the name banner comes out mid-page; the CV's own email carries the surname.
    [InlineData("CONTACT DETAILS\n+964 750 000 0000\nmail ari.nawzad.1990@example.test\nPERSONAL DETAILS\nNationality: x\nSKILLS\nExcel\nARI NAWZAD\nEDUCATION\n", "ARI NAWZAD")]
    // OCR lower-cased the surname; the first name is in the email.
    [InlineData("Shilan omer\nAccountant\nPersonal Information\nshilan77@example.test\nObjective\n", "Shilan Omer")]
    public void A_name_line_that_shares_a_word_with_the_cvs_email_is_the_name(string text, string expected) =>
        Assert.Equal(expected, NameHeuristic.Guess(text));

    [Fact]
    public void An_address_line_that_shares_a_word_with_the_email_does_not_hide_the_name()
    {
        const string text = "Rebaz Omar\nAccountant\nKurdistan Region\nkurdistan.eng@example.test\n";
        Assert.Equal("Rebaz Omar", NameHeuristic.Guess(text));
        Assert.Contains("Rebaz Omar", NameHeuristic.AllGuesses(text));
    }

    [Fact]
    public void Every_rules_guess_is_kept_for_redaction()
    {
        // The email rule picks the banner name; the top-line rule's guess is kept too, so both are hidden from the AI.
        const string text = "Dara Kamal\nSKILLS\nExcel\nLANA AZAD\nlana.azad@example.test\n";
        Assert.Equal(["LANA AZAD", "Dara Kamal"], NameHeuristic.AllGuesses(text));
    }

    [Fact]
    public void A_fragment_of_an_address_is_not_enough() =>
        Assert.Null(NameHeuristic.Guess("SKILLS\nExcel\nWORK HISTORY\nDan Smithers Ltd Partner\nsheridan.k@example.test\n" + string.Concat(Enumerable.Repeat("Item\n", 12))));

    [Theory]
    // A two-column table read out as label line, then ": value" line, with the surname in its own row.
    [InlineData("PERSONAL DETAILS\nFull Name\n: Aram Jalal\nSurname\n: Hamad\nPermanent Address\n: 12 Main Street\n", "Aram Jalal Hamad")]
    [InlineData("PERSONAL DETAILS\nFull Name\n: Aram Jalal Hamad\nSurname\n: Hamad\n", "Aram Jalal Hamad")]
    [InlineData("Full Name\nNationality\nAram Jalal\n", "Aram Jalal")] // no value taken from another label; the top lines give the name
    public void A_label_on_its_own_line_takes_the_value_below(string text, string expected) =>
        Assert.Equal(expected, NameHeuristic.Guess(text));

    [Fact]
    public void A_label_is_never_a_name() => Assert.Null(NameHeuristic.Guess("Full Name\nSurname\n"));

    [Fact]
    public void A_heading_that_shares_a_word_with_the_email_is_not_a_name() =>
        Assert.Null(NameHeuristic.Guess("CONTACT DETAILS\ncontact.details@example.test\nWork Experience\n"));

    private static (DocumentType, bool) Pick(DocumentGuess g) => (g.Type, g.Confident);
}
