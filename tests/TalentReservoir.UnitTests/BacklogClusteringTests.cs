using TalentReservoir.Domain.Backlog;
using TalentReservoir.Infrastructure.Demo;

namespace TalentReservoir.UnitTests;

public sealed class BacklogClusteringTests
{
    [Theory]
    [InlineData("RE: Application for the Accountant position – Dana Field", "accountant", "Dana Field")]
    [InlineData("FW: Fwd: accountants vacancy (ref 2023/14)", "accountant", null)]
    [InlineData("CV - Senior Software Engineer | dana.field@example.test", "senior software engineer", null)]
    [InlineData("[External] Re: Civil Engineer job 12.03.2024", "civil engineer", null)]
    [InlineData("My CV", "", null)]
    [InlineData("", "", null)]
    [InlineData("طلب وظيفة محاسب", "محاسب", null)]
    public void Subjects_reduce_to_the_words_that_name_a_role(string subject, string expected, string? name) =>
        Assert.Equal(expected, SubjectKey.From(subject, name));

    [Fact]
    public void The_senders_name_never_becomes_part_of_a_key()
    {
        Assert.Equal("data analyst", SubjectKey.From("Data Analyst - Morgan Kerrigan", "Morgan Kerrigan"));
        Assert.Equal("data analyst morgan kerrigan", SubjectKey.From("Data Analyst - Morgan Kerrigan")); // without the name it stays
    }

    [Fact]
    public void Similarity_joins_typos_but_keeps_different_roles_apart()
    {
        Assert.True(SubjectKey.Similarity("accountant", "acountant") >= SubjectClusters.Threshold);
        Assert.True(SubjectKey.Similarity("graphic designer", "graphics designer") >= SubjectClusters.Threshold);
        Assert.True(SubjectKey.Similarity("civil engineer", "software engineer") < SubjectClusters.Threshold);
        Assert.True(SubjectKey.Similarity("hr officer", "accounting officer") < SubjectClusters.Threshold);
        Assert.Equal(0, SubjectKey.Similarity("", "accountant"));
    }

    [Fact]
    public void Clusters_are_led_by_the_most_frequent_spelling_and_are_deterministic()
    {
        var t = DateTimeOffset.UnixEpoch;
        SubjectGroup[] groups = [new("acountant", 2, t, t), new("accountant", 40, t, t.AddDays(30)), new("data analyst", 10, t, t), new("", 9, t, t)];
        var clusters = SubjectClusters.Build(groups);
        Assert.Equal(2, clusters.Count);
        Assert.Equal(("accountant", 42), (clusters[0].Label, clusters[0].Emails));
        Assert.Equal(t.AddDays(30), clusters[0].Last);
        Assert.Equal(clusters.Select(c => c.Id), SubjectClusters.Build(groups.Reverse()).Select(c => c.Id));
    }

    /// <summary>
    /// Doc 10 Phase 9 acceptance, the clustering half: on 2,000 synthetic emails with 8 hidden jobs, mapping the top
    /// clusters (each to the job most of its emails were for, as an admin reading the label would) attributes ≥ 85 %
    /// of all emails correctly. Emails that name no job count as misses.
    /// </summary>
    [Fact]
    public void Mapping_the_top_clusters_of_a_synthetic_backlog_attributes_at_least_85_percent_correctly()
    {
        var emails = SyntheticBacklog.Generate(2_000, new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var keyed = emails.Select(e => (Key: SubjectKey.From(e.Subject, e.FromName), e)).ToList();
        var groups = keyed.GroupBy(x => x.Key).Select(g => new SubjectGroup(g.Key, g.Count(), g.Min(x => x.e.ReceivedAt), g.Max(x => x.e.ReceivedAt)));
        var clusters = SubjectClusters.Build(groups);

        // "Top clusters": those with at least 1 % of the backlog (what fits on the first screen).
        var mapped = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var cluster in clusters.Where(c => c.Emails >= emails.Count / 100))
        {
            var keys = cluster.Members.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            var job = keyed.Where(x => keys.Contains(x.Key) && x.e.Job >= 0).GroupBy(x => x.e.Job).OrderByDescending(g => g.Count()).First().Key;
            foreach (var key in keys) mapped[key] = job;
        }
        var correct = keyed.Count(x => x.e.Job >= 0 && mapped.TryGetValue(x.Key, out var job) && job == x.e.Job);
        var accuracy = (double)correct / emails.Count;
        Assert.True(accuracy >= 0.85, $"{accuracy:P1} attributed correctly with {mapped.Count} keys in {clusters.Count(c => c.Emails >= 20)} clusters.");
        Assert.InRange(clusters.Count(c => c.Emails >= emails.Count / 100), 8, 30); // few enough to map by hand
    }
}
