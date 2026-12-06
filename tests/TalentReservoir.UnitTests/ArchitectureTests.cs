using System.Reflection;
using System.Text.RegularExpressions;
using NetArchTest.Rules;
using TalentReservoir.Infrastructure.Tenancy;

namespace TalentReservoir.UnitTests;

public class ArchitectureTests
{
    private static readonly Assembly Domain = typeof(TalentReservoir.Domain.ProductInfo).Assembly;
    private static readonly Assembly Application = typeof(TalentReservoir.Application.Abstractions.IClock).Assembly;
    private static readonly Assembly Infrastructure = typeof(TalentReservoir.Infrastructure.DependencyInjection).Assembly;
    private static readonly Assembly Api = typeof(TalentReservoir.Api.Endpoints.SystemEndpoints).Assembly;
    private static readonly Assembly Worker = typeof(TalentReservoir.Worker.DependencyReporter).Assembly;

    [Fact]
    public void Domain_has_no_io_or_framework_dependencies()
    {
        var result = Types.InAssembly(Domain).ShouldNot().HaveDependencyOnAny(
            "TalentReservoir.Application", "TalentReservoir.Infrastructure", "Microsoft.EntityFrameworkCore",
            "Microsoft.AspNetCore", "Npgsql", "System.Net.Http").GetResult();
        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void Application_does_not_depend_on_infrastructure()
    {
        var result = Types.InAssembly(Application).ShouldNot().HaveDependencyOnAny(
            "TalentReservoir.Infrastructure", "TalentReservoir.Api", "TalentReservoir.Worker",
            "Microsoft.EntityFrameworkCore", "Npgsql").GetResult();
        Assert.True(result.IsSuccessful, Describe(result));
    }

    /// <summary>CLAUDE.md rule 1: no document/image parsing in the .NET processes. All parsing is in the extractor.</summary>
    [Theory]
    [InlineData("UglyToad.PdfPig")]
    [InlineData("itext")]
    [InlineData("PdfSharp")]
    [InlineData("DocumentFormat.OpenXml")]
    [InlineData("NPOI")]
    [InlineData("SixLabors.ImageSharp")]
    [InlineData("Magick.NET")]
    [InlineData("Docnet")]
    [InlineData("PDFiumSharp")]
    [InlineData("Tesseract")]
    public void Dotnet_processes_reference_no_document_parsers(string forbidden)
    {
        foreach (var asm in new[] { Domain, Application, Infrastructure, Api, Worker })
        {
            var refs = asm.GetReferencedAssemblies().Select(a => a.Name ?? "");
            Assert.DoesNotContain(refs, r => r.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>ADR 0002: IgnoreQueryFilters only in allow-listed system jobs (matched by repo-relative path).</summary>
    [Fact]
    public void IgnoreQueryFilters_only_in_allow_listed_files()
    {
        var offenders = Offenders(IgnoreFiltersCall, SystemJobs.AllowList);
        Assert.True(offenders.Count == 0, "IgnoreQueryFilters outside SystemJobs.AllowList: " + string.Join(", ", offenders));
    }

    /// <summary>Raw SQL bypasses the tenant filter: only allow-listed files may use it (always parameterised).</summary>
    [Fact]
    public void Raw_sql_only_in_allow_listed_files()
    {
        var offenders = Offenders(RawSqlCall, SystemJobs.RawSqlAllowList);
        Assert.True(offenders.Count == 0, "Raw SQL outside SystemJobs.RawSqlAllowList: " + string.Join(", ", offenders));
    }

    [Theory]
    [InlineData("db.Things.IgnoreQueryFilters()")]
    [InlineData("db.Things\n    .IgnoreQueryFilters ( )")]
    public void IgnoreQueryFilters_detection_survives_formatting(string code) =>
        Assert.Matches(IgnoreFiltersCall, code.Replace("\\n", "\n", StringComparison.Ordinal));

    private static readonly Regex IgnoreFiltersCall = new(@"\bIgnoreQueryFilters\s*[<(]", RegexOptions.Compiled);
    private static readonly Regex RawSqlCall = new(@"\b(FromSql\w*|SqlQuery\w*|ExecuteSql\w*)\s*[<(]", RegexOptions.Compiled);

    private static List<string> Offenders(Regex pattern, IReadOnlySet<string> allowList) =>
        SourceFiles()
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(RepoRoot(), f).Replace('\\', '/'))
            .Where(rel => pattern.IsMatch(File.ReadAllText(Path.Combine(RepoRoot(), rel))))
            .Where(rel => !allowList.Contains(rel))
            .ToList();

    /// <summary>
    /// Rule 6 and rule 1 for IMAP (ADR 0022): the mail-source code never writes to a mailbox (STORE, COPY, MOVE,
    /// EXPUNGE, APPEND, folder changes, read-write SELECT) and never parses MIME (whole messages or body parts).
    /// </summary>
    [Fact]
    public void Mail_sources_never_write_to_a_mailbox_or_parse_mime()
    {
        // Every source file that uses MailKit (review L7). Within these files the generic names (Append, Create,
        // Delete, CopyTo…) are forbidden in both forms; Create and Replace only on a plain receiver (not the result of a
        // call, such as a compiled regex), and DecoderFilter.Create is allowed.
        var forbidden = new Regex(
            @"\.(AddFlags|RemoveFlags|SetFlags|Store|Expunge|Subscribe|Unsubscribe|AddLabels|RemoveLabels|SetLabels|GetMessage|GetBodyPart|SetAnnotations|SetKeywords|AddKeywords|RemoveKeywords|Append|Delete|Rename|MoveTo|CopyTo|Sort)(Async)?\s*\("
            + @"|(?<![)\]]|DecoderFilter)\.(Create|Replace)(Async)?\s*\("
            + @"|\.OpenAsync\s*\((?!\s*FolderAccess\.ReadOnly\b)|\.Open\s*\((?!\s*FolderAccess\.ReadOnly\b)"
            + @"|FolderAccess\.ReadWrite|\(FolderAccess\)|\bMimeParser\b|\bMimeMessage\.Load|\bMimeEntity\.Load", RegexOptions.Compiled);
        var offenders = SourceFiles()
            .Where(f => File.ReadAllText(f).Contains("using MailKit", StringComparison.Ordinal))
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, line, i)))
            .Where(x => !x.line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .Where(x => forbidden.IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(RepoRoot(), x.f)}:{x.i + 1}")
            .ToList();
        Assert.True(offenders.Count == 0, "Mailbox write or MIME parsing in mail-source code: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// ADR 0003: the API never contacts a mail provider and never decrypts mail credentials; both happen in the Worker.
    /// </summary>
    [Fact]
    public void Api_never_decrypts_mail_credentials_or_calls_a_mail_provider()
    {
        var forbidden = new Regex(@"\b(ConfigOf|Unprotect)\s*\(|\b(IMailSource|GraphMailSource|GraphTokenProvider|GmailMailSource|GoogleTokenProvider|AddMailIngestion|MailSyncer|MailSourceTester)\b", RegexOptions.Compiled);
        var offenders = SourceFiles()
            .Where(f => f.Contains($"{Path.DirectorySeparatorChar}TalentReservoir.Api{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => forbidden.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(RepoRoot(), f))
            // Its own Data Protection purpose for the passkey ceremony cookie (ADR 0021): no mail credential in reach.
            .Where(rel => rel != Path.Combine("src", "TalentReservoir.Api", "Security", "PasskeyCeremony.cs")
                || File.ReadAllText(Path.Combine(RepoRoot(), rel)).Contains("ConfigOf", StringComparison.Ordinal))
            .ToList();
        Assert.True(offenders.Count == 0, "Mail provider or credential decryption in the API: " + string.Join(", ", offenders));
    }

    /// <summary>CLAUDE.md rule 15: the product name appears only in ProductInfo (server side).</summary>
    [Fact]
    public void Product_name_is_only_in_ProductInfo()
    {
        var offenders = SourceFiles()
            .Where(f => Path.GetFileName(f) != "ProductInfo.cs")
            .Where(f => File.ReadAllText(f).Contains("Talent Reservoir", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(RepoRoot(), f))
            .ToList();
        Assert.True(offenders.Count == 0, "Product name hard-coded in: " + string.Join(", ", offenders));
    }

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TalentReservoir.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found.");
    }

    private static string Describe(TestResult r) =>
        r.IsSuccessful ? "" : "Violations: " + string.Join(", ", r.FailingTypeNames ?? []);
}
