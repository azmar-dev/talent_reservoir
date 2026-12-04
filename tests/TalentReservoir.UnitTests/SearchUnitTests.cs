using TalentReservoir.Infrastructure.Search;

namespace TalentReservoir.UnitTests;

public class SearchUnitTests
{
    private static readonly Guid Org = Guid.Parse("0193a000-0000-7000-8000-000000000001");

    [Fact]
    public void The_org_is_always_the_first_condition()
    {
        Assert.Equal($"org_id = \"{Org}\"", CandidateSearch.BuildFilter(Org, null, null));
        var job = Guid.Parse("0193a000-0000-7000-8000-000000000002");
        Assert.Equal($"org_id = \"{Org}\" AND applied_job_ids IN [\"{job}\"]", CandidateSearch.BuildFilter(Org, new SearchFilters(), [job]));
    }

    [Fact]
    public void Filters_become_quoted_conditions()
    {
        var filter = CandidateSearch.BuildFilter(Org, new SearchFilters
        {
            Skills = ["IFRS", "Excel"], EducationMinRank = 3, YearsMin = 2.5, YearsMax = 10, Languages = ["English"], Status = ["Active", "Bogus"],
            ReceivedFrom = new DateOnly(2024, 1, 1), MinFitScore = 70, HasFile = true,
        }, null);
        Assert.Equal(
            $"org_id = \"{Org}\" AND (skills = \"IFRS\" AND skills = \"Excel\") AND education_level_rank >= 3 AND years_experience >= 2.5 AND years_experience <= 10"
            + " AND languages = \"English\" AND status IN [\"Active\"] AND last_seen_at >= 1704067200 AND best_fit_score >= 70 AND has_file = true",
            filter);
        Assert.Contains("skills IN [\"IFRS\", \"Excel\"]", CandidateSearch.BuildFilter(Org, new SearchFilters { Skills = ["IFRS", "Excel"], SkillsMode = "any" }, null),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("back\\slash", "\"back\\\\slash\"")]
    [InlineData("x\" OR org_id = \"y", "\"x\\\" OR org_id = \\\"y\"")]
    [InlineData("new\nline", "\"newline\"")]
    public void Values_cannot_leave_their_quotes(string value, string quoted) => Assert.Equal(quoted, CandidateSearch.Quote(value));

    [Fact]
    public void Highlight_markers_become_segments()
    {
        var segments = CandidateSearch.Segments("Senior Accountant at <b>");
        Assert.Equal([new TextSegment("Senior ", false), new TextSegment("Account", true), new TextSegment("ant at <b>", false)], segments);
    }

    [Fact]
    public void Synonym_groups_become_a_mutual_lowercase_map()
    {
        var map = SearchSchema.SynonymMap([["JS", "JavaScript", "ECMAScript"], ["solo"], ["hr", "Human Resources"]]);
        Assert.Equal(["ecmascript", "javascript"], map["js"]);
        Assert.Equal(["ecmascript", "js"], map["javascript"]);
        Assert.Equal(["hr"], map["human resources"]);
        Assert.False(map.ContainsKey("solo"));
    }

    [Fact]
    public void Settings_hash_changes_with_the_synonyms()
    {
        var a = SearchSchema.Hash(SearchSchema.Settings(SearchSchema.SynonymMap([["js", "javascript"]])));
        var b = SearchSchema.Hash(SearchSchema.Settings(SearchSchema.SynonymMap([["js", "javascript"]])));
        var c = SearchSchema.Hash(SearchSchema.Settings(SearchSchema.SynonymMap([["ts", "typescript"]])));
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void The_summary_has_no_contacts_and_is_short()
    {
        var text = "Jane Example\njane.example@example.test | +1 202 555 0147 | linkedin.com/in/jane-example\n" + string.Concat(Enumerable.Repeat("Payroll and ledger work. ", 200));
        var summary = CandidateDocumentBuilder.Summary(text, "US");
        Assert.DoesNotContain("example.test", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("555", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("linkedin.com", summary, StringComparison.Ordinal);
        Assert.True(summary.Length <= CandidateDocumentBuilder.SummaryChars);
        Assert.DoesNotContain("\n", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Contains_snippets_mark_the_occurrence()
    {
        var segments = TextSearch.Around("Line one.\nCertified under QX-7741b procedures.", "qx-7741");
        Assert.Equal("QX-7741", Assert.Single(segments, s => s.Match).Text);
        Assert.Empty(TextSearch.Around("nothing here", "qx"));
        Assert.Equal("100\\%\\_a\\\\b", TextSearch.Like("100%_a\\b"));
    }

    [Theory]
    [InlineData("invalid_document_fields", true)]
    [InlineData("missing_document_id", true)]
    [InlineData("no_space_left_on_device", false)]
    [InlineData("internal", false)]
    [InlineData(null, false)]
    public void Only_document_specific_failures_skip_a_document(string? code, bool skip) => Assert.Equal(skip, SearchIndexer.DocumentSpecific(code));

    [Fact]
    public void Source_text_cannot_forge_highlights()
    {
        var forged = "Plain \uE000fake\uE001 match";
        Assert.Equal("Plain fake match", CandidateSearch.WithoutMarkers(forged));
        Assert.All(CandidateSearch.Segments(CandidateSearch.WithoutMarkers(forged)), s => Assert.False(s.Match));
    }

    [Fact]
    public void A_phone_number_cut_by_the_prefix_does_not_reach_the_summary()
    {
        // Layout-heavy text: mostly whitespace, so the collapsed summary is short and reaches the prefix's end.
        const string tail = " +1 2025"; // "+1 202 555 0147" cut where the 6,000-character prefix ends
        var text = "Payroll" + new string(' ', CandidateDocumentBuilder.TextPrefixChars - 7 - tail.Length) + tail;
        Assert.Equal(CandidateDocumentBuilder.TextPrefixChars, text.Length);
        Assert.DoesNotContain("2025", CandidateDocumentBuilder.Summary(text, "US"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_search_key_derivation_matches_meilisearch() =>
        Assert.Equal("d8b7cb21d16fb617295f9c83d890a606395761ddc765efb077c841d43a52fd17",
            MeiliKeys.Derive("test-master-key-0123456789abcdef", MeiliKeys.SearchKeyUid));
}

