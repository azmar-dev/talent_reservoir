using System.Reflection;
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

    /// <summary>ADR 0002: IgnoreQueryFilters only in allow-listed system jobs.</summary>
    [Fact]
    public void IgnoreQueryFilters_only_in_allow_listed_files()
    {
        var offenders = SourceFiles()
            .Where(f => File.ReadAllText(f).Contains(".IgnoreQueryFilters(", StringComparison.Ordinal))
            .Where(f => !SystemJobs.AllowList.Contains(Path.GetFileName(f)))
            .Select(f => Path.GetRelativePath(RepoRoot(), f))
            .ToList();
        Assert.True(offenders.Count == 0, "IgnoreQueryFilters outside SystemJobs.AllowList: " + string.Join(", ", offenders));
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
