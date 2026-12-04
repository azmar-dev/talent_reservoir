using System.Text.Json;

namespace TalentReservoir.UnitTests;

/// <summary>The eval corpus is synthetic and complete (CLAUDE.md rule 8); the eval itself runs behind TALENT_RESERVOIR_LLM_EVAL=1.</summary>
public class EvalCorpusTests
{
    private static string Dir(string sub)
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "TalentReservoir.sln"))) dir = Path.GetDirectoryName(dir)!;
        return Path.Combine(dir, "tests", "fixtures", "eval", sub);
    }

    [Fact]
    public void Thirty_cvs_each_with_expected_data_and_only_invented_contacts()
    {
        var cvs = Directory.GetFiles(Dir("cvs"), "cv-*.txt");
        Assert.Equal(30, cvs.Length);
        foreach (var cv in cvs)
        {
            var text = File.ReadAllText(cv);
            Assert.True(File.Exists(Path.ChangeExtension(cv, null) + ".expected.json"), cv);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"[\w.+-]+@[\w.-]+"))
                Assert.EndsWith("@example.test", m.Value, StringComparison.Ordinal);
            Assert.Matches(@"\+1 202 555 01\d\d", text);
            using var expected = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(cv, null) + ".expected.json"));
            Assert.NotEmpty(expected.RootElement.GetProperty("experience").EnumerateArray());
        }
    }

    [Fact]
    public void Each_injection_fixture_names_its_clean_twin()
    {
        var files = Directory.GetFiles(Dir("injection"), "inj-*.txt");
        Assert.True(files.Length >= 5);
        foreach (var f in files)
        {
            using var meta = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(f, ".json")));
            Assert.True(File.Exists(Path.Combine(Dir("cvs"), meta.RootElement.GetProperty("twin").GetString() + ".txt")));
        }
    }
}
