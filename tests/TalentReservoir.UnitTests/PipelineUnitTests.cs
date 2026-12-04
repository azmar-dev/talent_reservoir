using System.Text;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Pipeline;

namespace TalentReservoir.UnitTests;

/// <summary>Phase 4: magic-byte allow-list, SimHash, retry backoff, storage keys and ClamAV heuristic mapping.</summary>
public class PipelineUnitTests
{
    public static TheoryData<byte[], string?> Signatures => new()
    {
        { "%PDF-1.7\n"u8.ToArray(), "application/pdf" },
        { [.. "\r\n\r\n"u8, .. "%PDF-1.4"u8], "application/pdf" }, // header within the first 1 KB
        { [.. "PK\x03\x04"u8, 20, 0], "application/zip" },
        { [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0], "application/x-ole-storage" },
        { "{\\rtf1\\ansi"u8.ToArray(), "application/rtf" },
        { [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10], "image/jpeg" },
        { [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0], "image/png" },
        { "II*\0\x08\0"u8.ToArray(), "image/tiff" },
        { [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBPVP8 "u8], "image/webp" },
        { "Robin Sample\nSenior Accountant\n"u8.ToArray(), "text/plain" },
        { [0xEF, 0xBB, 0xBF, .. "روبن نموونە\n"u8], "text/plain" },
        { [0xFF, 0xFE, 0x41, 0x00, 0x42, 0x00], "text/plain" },
        { [.. "MZ"u8, 0x90, 0, 3, 0], null },
        { [.. "MZ"u8, 0x90, 0, .. "%PDF-1.7\n"u8], null }, // polyglot: never a PDF (review M4)
        { [0x7F, .. "ELF"u8, 2, 1], null },
        { "#!/bin/sh\necho hi\n"u8.ToArray(), null },
        { "GIF89a"u8.ToArray(), null }, // not on the allow-list (doc 03 §2)
        { [0, 0, 0, 0x18, .. "ftypheic"u8], null },
        { [1, 2, 3, 0, 5, 6], null },
        { [], null },
    };

    [Theory, MemberData(nameof(Signatures))]
    public void Detects_only_allowed_types_from_their_bytes(byte[] head, string? mime) =>
        Assert.Equal(mime, FileSignature.Detect(head)?.Mime);

    [Theory]
    [InlineData("%PDF-1.7", "pdf")]
    [InlineData("{\\rtf1", "rtf")]
    [InlineData("plain words", "txt")]
    public void The_stored_extension_comes_from_the_bytes(string head, string ext) =>
        Assert.Equal(ext, FileSignature.Detect(Encoding.ASCII.GetBytes(head))?.Extension);

    [Fact]
    public void Office_containers_get_their_extension_from_the_extractor()
    {
        Assert.Null(FileSignature.Detect("PK\x03\x04 rest"u8)?.Extension);
        Assert.Equal("docx", StoredFile.ExtensionForKind("docx"));
        Assert.Equal("doc", StoredFile.ExtensionForKind("doc"));
        Assert.Null(StoredFile.ExtensionForKind("image"));
    }

    [Fact]
    public void Text_cut_in_the_middle_of_a_character_is_still_text()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('€', 5000))[..FileSignature.HeadLength];
        Assert.False(System.Text.Unicode.Utf8.IsValid(bytes));
        Assert.Equal("text/plain", FileSignature.Detect(bytes)?.Mime);
    }

    [Fact]
    public void SimHash_keeps_near_duplicates_close_and_different_texts_apart()
    {
        const string cv = "robin sample senior accountant experience 2018 2025 accountant at example trading company monthly closing " +
                          "reconciliation and reporting 2014 2018 assistant accountant at placeholder industries payables and receivables " +
                          "education bachelor of accounting example university 2014 skills budgeting payroll financial reporting spreadsheets auditing tax filing";
        var edited = cv.Replace("2025", "2026", StringComparison.Ordinal) + " languages english arabic";
        const string other = "jordan example software engineer experience 2019 2025 backend developer at sample systems building apis " +
                             "databases and cloud services education master of computer science skills csharp sql docker kubernetes";

        Assert.Equal(SimHash.Compute(cv), SimHash.Compute(cv));
        Assert.InRange(SimHash.Distance(SimHash.Compute(cv), SimHash.Compute(edited)), 0, 12);
        Assert.True(SimHash.Distance(SimHash.Compute(cv), SimHash.Compute(other)) > 15);
        Assert.Equal(0, SimHash.Compute(""));
        Assert.NotEqual(0, SimHash.Compute("one two"));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(20, 30)]
    public void Retries_back_off_exponentially_up_to_30_minutes(int attempts, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), PipelineJob.RetryDelay(attempts));

    [Fact]
    public void Storage_keys_are_content_addressed_per_org()
    {
        var org = Guid.Parse("0193a1b2-0000-7000-8000-000000000001");
        var sha = Convert.FromHexString("ab" + new string('0', 62));
        Assert.Equal($"org/{org}/sha256/ab/ab{new string('0', 62)}", StoredFile.KeyFor(org, sha));
    }

    [Theory]
    [InlineData("Robin CV.PDF", "pdf")]
    [InlineData("cv.final.docx", "docx")]
    [InlineData("noext", null)]
    [InlineData("trailing.", null)]
    [InlineData("weird.p/df", null)]
    [InlineData("long.abcdefghijk", null)]
    [InlineData(null, null)]
    public void Extensions_are_short_and_safe(string? name, string? ext) => Assert.Equal(ext, StoredFile.ExtensionOf(name));

    [Theory]
    [InlineData("Heuristics.Encrypted.PDF", RejectReasons.Encrypted)]
    [InlineData("Heuristics.Encrypted.Zip", RejectReasons.Encrypted)]
    [InlineData("Heuristics.OLE2.ContainsMacros", RejectReasons.MacroEnabled)]
    [InlineData("Heuristics.Limits.Exceeded.MaxFileSize", RejectReasons.TooLarge)]
    [InlineData("Win.Test.EICAR_HDB-1", null)]
    [InlineData("Heuristics.Broken.Executable", null)] // a real alert, not a refusal
    [InlineData(null, null)]
    public void ClamAV_heuristics_that_mean_refuse_are_not_infected_alerts(string? signature, string? reason) =>
        Assert.Equal(reason, AttachmentTransitions.HeuristicReason(signature));
}
