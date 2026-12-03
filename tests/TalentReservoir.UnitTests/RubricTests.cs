using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Scoring;

namespace TalentReservoir.UnitTests;

public sealed class RubricTests
{
    /// <summary>The doc 04 §6 example (language uses min_level, ADR 0008).</summary>
    public const string DocExample = """
        {
          "version": 3,
          "criteria": [
            { "id": "c1", "kind": "skill", "value": "IFRS", "importance": "must", "weight": 3 },
            { "id": "c2", "kind": "years_experience", "min": 5, "importance": "must", "weight": 3 },
            { "id": "c3", "kind": "education", "min_level": "Bachelor", "fields": ["Accounting","Finance"], "importance": "must", "weight": 2 },
            { "id": "c4", "kind": "skill", "value": "ERPNext", "importance": "nice", "weight": 2 },
            { "id": "c5", "kind": "language", "value": "English", "min_level": "Professional", "importance": "nice", "weight": 1 },
            { "id": "c6", "kind": "custom", "text": "Experience in oil & gas or refinery environment", "importance": "nice", "weight": 2 },
            { "id": "c7", "kind": "certification", "value": "CPA", "importance": "nice", "weight": 1 }
          ],
          "knockout": ["c1","c2"]
        }
        """;

    private static RubricCriterion C(string id, string kind, string importance = "nice", int weight = 1, string? value = null,
        decimal? min = null, string? minLevel = null, List<string>? fields = null, string? text = null) =>
        new() { Id = id, Kind = kind, Importance = importance, Weight = weight, Value = value, Min = min, MinLevel = minLevel, Fields = fields, Text = text };

    [Fact]
    public void The_documented_example_is_valid_and_round_trips()
    {
        var rubric = Rubric.FromJson(DocExample);
        Assert.Empty(rubric.Validate());
        Assert.Equal(3, rubric.Version);
        Assert.Equal(7, rubric.Criteria.Count);
        Assert.Equal(["Accounting", "Finance"], rubric.Criteria[2].Fields!);
        var again = Rubric.FromJson(rubric.ToJson());
        Assert.Equal(rubric.ToJson(), again.ToJson());
        Assert.Contains("\"min_level\":\"Bachelor\"", rubric.ToJson(), StringComparison.Ordinal); // stored shape is snake_case
    }

    [Fact]
    public void Empty_rubric_is_valid() => Assert.Empty(Rubric.Empty.Validate());

    [Fact]
    public void Normalized_trims_text_and_drops_fields_the_kind_does_not_use()
    {
        var r = new Rubric
        {
            Criteria = [C("a", RubricKind.Skill, value: "  Excel ", min: 3, text: "ignored", fields: ["x"]), C("b", RubricKind.Custom, text: " Site work ", value: "ignored")],
        }.Normalized();
        Assert.Equal("Excel", r.Criteria[0].Value);
        Assert.Null(r.Criteria[0].Min);
        Assert.Null(r.Criteria[0].Text);
        Assert.Null(r.Criteria[0].Fields);
        Assert.Equal("Site work", r.Criteria[1].Text);
        Assert.Null(r.Criteria[1].Value);
    }

    public static TheoryData<RubricCriterion, string> Invalid => new()
    {
        { C("c1", RubricKind.Skill), "criteria[0].value" },
        { C("c1", RubricKind.Skill, value: new string('x', 101)), "criteria[0].value" },
        { C("c1", RubricKind.Skill, value: "Excel\nWord"), "criteria[0].value" },
        { C("c1", RubricKind.YearsExperience), "criteria[0].min" },
        { C("c1", RubricKind.YearsExperience, min: -1), "criteria[0].min" },
        { C("c1", RubricKind.YearsExperience, min: 51), "criteria[0].min" },
        { C("c1", RubricKind.YearsExperience, min: 2.25m), "criteria[0].min" },
        { C("c1", RubricKind.Education, minLevel: "Bachelors"), "criteria[0].minLevel" },
        { C("c1", RubricKind.Education, minLevel: "Bachelor", fields: [""]), "criteria[0].fields[0]" },
        { C("c1", RubricKind.Language, value: "English", minLevel: "Good"), "criteria[0].minLevel" },
        { C("c1", RubricKind.Language, minLevel: "Native"), "criteria[0].value" },
        { C("c1", RubricKind.Custom), "criteria[0].text" },
        { C("c1", RubricKind.Custom, text: new string('x', 301)), "criteria[0].text" },
        { C("c1", "salary", value: "x"), "criteria[0].kind" },
        { C("c1", RubricKind.Skill, importance: "should", value: "x"), "criteria[0].importance" },
        { C("c1", RubricKind.Skill, weight: 0, value: "x"), "criteria[0].weight" },
        { C("c1", RubricKind.Skill, weight: 6, value: "x"), "criteria[0].weight" },
        { C("has space", RubricKind.Skill, value: "x"), "criteria[0].id" },
        { C("c1", RubricKind.Custom, text: "Male candidates under 30"), "criteria[0].text" },
        { C("c1", RubricKind.Custom, text: "Must be a Muslim"), "criteria[0].text" },
        { C("c1", RubricKind.Skill, value: "Iraqi nationality"), "criteria[0].value" },
        { C("c1", RubricKind.Custom, text: "يفضل الذكور"), "criteria[0].text" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Invalid_criteria_are_reported_by_field(RubricCriterion criterion, string field) =>
        Assert.Contains(field, new Rubric { Criteria = [criterion] }.Validate().Keys);

    [Fact]
    public void Ids_must_be_unique()
    {
        var errors = new Rubric { Criteria = [C("c1", RubricKind.Skill, value: "A"), C("c1", RubricKind.Skill, value: "B")] }.Validate();
        Assert.Contains("criteria[1].id", errors.Keys);
    }

    [Fact]
    public void Too_many_criteria_are_rejected()
    {
        var many = Enumerable.Range(1, Rubric.MaxCriteria + 1).Select(i => C($"c{i}", RubricKind.Skill, value: $"Skill {i}")).ToList();
        Assert.Contains("criteria", new Rubric { Criteria = many }.Validate().Keys);
    }

    [Theory]
    [InlineData("c9", "Unknown criterion.")]
    [InlineData("c2", "Only 'must' criteria can be knockouts ('c2').")]
    public void Knockouts_must_name_existing_must_criteria(string id, string message)
    {
        var r = new Rubric
        {
            Criteria = [C("c1", RubricKind.Skill, importance: "must", value: "A"), C("c2", RubricKind.Skill, value: "B")],
            Knockout = [id],
        };
        Assert.Equal(message, r.Validate()["knockout"]);
        Assert.Equal("A criterion is listed twice.", (new Rubric { Criteria = r.Criteria, Knockout = ["c1", "c1"] }).Validate()["knockout"]);
    }
}

public sealed class ProtectedAttributesTests
{
    [Theory]
    [InlineData("Applicants aged 25-35", "aged")]
    [InlineData("Female only", "Female")]
    [InlineData("Married preferred", "Married")]
    [InlineData("Christian or Muslim", "Christian")]
    [InlineData("Iraqi nationals", "nationals")]
    [InlineData("Send a recent photo", "photo")]
    [InlineData("No disability", "disability")]
    [InlineData("under 30 years old", "years old")]
    [InlineData("Applicants under 30", "under 30")]
    [InlineData("Men preferred", "Men")]
    [InlineData("Young ladies for reception", "Young")]
    [InlineData("Not more than 35", "Not more than 35")]
    [InlineData("Max 40 for site work", "Max 40")]
    [InlineData("Must wear hijab", "hijab")]
    [InlineData("Non-smoker", "Non-smoker")]
    public void Finds_english_terms(string text, string term) => Assert.Equal(term, ProtectedAttributes.FindTerm(text));

    // Arabic and Kurdish, including spelling variants, diacritics, tatweel and attached prefixes.
    [Theory]
    [InlineData("الحالة الاجتماعية: أعزب")]
    [InlineData("الجنسية عراقية")]
    [InlineData("الجنسيه عراقيه")]
    [InlineData("انثى فقط")]
    [InlineData("أنثى فقط")]
    [InlineData("يفضل الذكور")]
    [InlineData("ذكر")]
    [InlineData("لا يزيد عمر المتقدم عن 30 سنة")]
    [InlineData("السن أقل من ٣٠")]
    [InlineData("شباب فقط")]
    [InlineData("الجنـــسية")]
    [InlineData("الجِنسِيّة")]
    [InlineData("والمسلمين فقط")]
    [InlineData("مسيحية")]
    [InlineData("تەمەن لە خوار ٣٠")]
    [InlineData("تەمەنی ٢٥ بۆ ٣٥")]
    [InlineData("ڕەگەز: نێر")]
    [InlineData("ئایینی")]
    [InlineData("نەتەوەی کورد")]
    public void Finds_arabic_and_kurdish_terms(string text) => Assert.NotNull(ProtectedAttributes.FindTerm(text));

    [Theory]
    [InlineData("Health and safety (HSE) supervision")]
    [InlineData("Kurdish")]
    [InlineData("Arabic")]
    [InlineData("Single sign-on (SSO)")]
    [InlineData("Man-hours planning")]
    [InlineData("Language: English")]
    [InlineData("Management experience in oil & gas")]
    [InlineData("Project manager in a refinery environment")]
    [InlineData("Minimum 10 years of experience")]
    [InlineData("Managed over 50 staff")]
    [InlineData("Projects over 20 km of pipeline")]
    [InlineData("Work at height certificate")]
    [InlineData("محاسبة مالية")]
    [InlineData("خبرة في السنة المالية")]
    [InlineData("سنوات الخبرة")]
    [InlineData("إدارة الديون")]
    [InlineData("ذكاء اصطناعي")]
    [InlineData("مسلّمات المشروع")]
    [InlineData("ئەزموونی کار لە کۆمپانیای نەوت")]
    [InlineData("زمانی ئینگلیزی")]
    public void Ordinary_job_words_are_allowed(string text) => Assert.Null(ProtectedAttributes.FindTerm(text));

    [Fact]
    public void Criterion_ids_are_checked_too()
    {
        Assert.Equal("male", ProtectedAttributes.FindTermInId("male_only"));
        Assert.Null(ProtectedAttributes.FindTermInId("c1"));
        var errors = new Rubric { Criteria = [new RubricCriterion { Id = "female-only", Kind = RubricKind.Skill, Value = "Excel", Importance = "nice" }] }.Validate();
        Assert.Contains("criteria[0].id", errors.Keys);
    }
}

public sealed class JobLifecycleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private static Job New(JobStatus status, bool legacy = false) =>
        new() { Code = "JOB-2026-0042-C", CodePrefix = "JOB", CodeYear = 2026, CodeSeq = 42, Title = "Accountant", Status = status, IsLegacy = legacy };

    [Theory]
    [InlineData(JobStatus.Draft, "Open,Archived")]
    [InlineData(JobStatus.Open, "Closed")]
    [InlineData(JobStatus.Closed, "Open,Archived")]
    [InlineData(JobStatus.Archived, "Closed")]
    [InlineData(JobStatus.Legacy, "Archived")]
    public void Allowed_moves(JobStatus from, string to)
    {
        var job = New(from);
        Assert.Equal(to, string.Join(',', JobLifecycle.NextStatuses(job)));
    }

    [Fact]
    public void Archived_legacy_jobs_go_back_to_legacy()
    {
        var job = New(JobStatus.Archived, legacy: true);
        Assert.Equal([JobStatus.Legacy], JobLifecycle.NextStatuses(job));
    }

    [Fact]
    public void Opening_sets_the_open_date_and_closing_sets_the_close_date()
    {
        var job = New(JobStatus.Draft);
        Assert.True(JobLifecycle.Move(job, JobStatus.Open, Now));
        Assert.Equal(Now, job.OpensAt);
        job.ClosesAt = Now.AddDays(30);
        Assert.True(JobLifecycle.Move(job, JobStatus.Closed, Now.AddDays(1)));
        Assert.Equal(Now.AddDays(1), job.ClosesAt);
        Assert.True(JobLifecycle.Move(job, JobStatus.Open, Now.AddDays(2)));
        Assert.Null(job.ClosesAt); // reopened: the past end date is cleared
        Assert.Equal(Now, job.OpensAt);
    }

    [Fact]
    public void Closing_never_sets_a_close_date_before_the_open_date()
    {
        var job = New(JobStatus.Draft);
        job.OpensAt = Now.AddDays(7);
        Assert.True(JobLifecycle.Move(job, JobStatus.Open, Now));
        Assert.True(JobLifecycle.Move(job, JobStatus.Closed, Now.AddDays(1)));
        Assert.Equal(job.OpensAt, job.ClosesAt);
    }

    [Fact]
    public void Forbidden_moves_change_nothing()
    {
        var job = New(JobStatus.Open);
        Assert.False(JobLifecycle.Move(job, JobStatus.Draft, Now));
        Assert.False(JobLifecycle.Move(job, JobStatus.Legacy, Now));
        Assert.Equal(JobStatus.Open, job.Status);
        Assert.False(JobLifecycle.IsEditable(New(JobStatus.Archived)));
    }
}
