using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.UnitTests;

public sealed class SecretValueTests : IDisposable
{
    private readonly string _file = Path.GetTempFileName();

    [Fact]
    public void File_wins_over_plain_value_and_is_trimmed()
    {
        File.WriteAllText(_file, "from-file\n");
        var cfg = new Dictionary<string, string?> { ["X"] = "plain", ["X_FILE"] = _file };
        Assert.Equal("from-file", SecretValue.Read(k => cfg.GetValueOrDefault(k), "X"));
    }

    [Fact]
    public void Empty_file_counts_as_not_set()
    {
        File.WriteAllText(_file, " \n");
        var cfg = new Dictionary<string, string?> { ["X_FILE"] = _file };
        Assert.Null(SecretValue.Read(k => cfg.GetValueOrDefault(k), "X"));
        Assert.Throws<InvalidOperationException>(() => SecretValue.Require(k => cfg.GetValueOrDefault(k), "X"));
    }

    [Fact]
    public void Falls_back_to_plain_value()
    {
        var cfg = new Dictionary<string, string?> { ["X"] = "plain" };
        Assert.Equal("plain", SecretValue.Read(k => cfg.GetValueOrDefault(k), "X"));
    }

    [Fact]
    public void Missing_file_throws_without_revealing_the_path()
    {
        var cfg = new Dictionary<string, string?> { ["X_FILE"] = "/nonexistent/secret-path" };
        var ex = Assert.Throws<InvalidOperationException>(() => SecretValue.Read(k => cfg.GetValueOrDefault(k), "X"));
        Assert.DoesNotContain("secret-path", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Require_throws_when_absent()
    {
        Assert.Throws<InvalidOperationException>(() => SecretValue.Require(_ => null, "X"));
    }

    public void Dispose() => File.Delete(_file);
}
