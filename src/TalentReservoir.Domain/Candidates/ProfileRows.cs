using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Candidates;

public enum ProfileSource { Llm, Manual }

/// <summary>A skill name per org; a synonym points at its canonical skill (doc 02, doc 04 §4).</summary>
public sealed class Skill : IOrgScoped
{
    public const int MaxNameLength = 100;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public required string Name { get; set; }
    public Guid? CanonicalId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The rows below are rebuilt from the primary document's extraction; <see cref="ProfileSource.Manual"/> rows win.</summary>
public sealed class CandidateSkill : IOrgScoped
{
    public Guid OrgId { get; set; }
    public Guid CandidateId { get; set; }
    public Guid SkillId { get; set; }
    public decimal? Years { get; set; }
    public string? Level { get; set; }
    public ProfileSource Source { get; set; }
}

public sealed class CandidateExperience : IOrgScoped
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid CandidateId { get; set; }
    public int Ordinal { get; set; }
    public required string Title { get; set; }
    public required string TitleNormalized { get; set; }
    public string? Company { get; set; }
    public string? Industry { get; set; }
    public string? Seniority { get; set; }

    /// <summary>"YYYY-MM" or "YYYY", as extracted (doc 04 §4).</summary>
    public string? StartDate { get; set; }
    public string? EndDate { get; set; }
    public bool IsCurrent { get; set; }
    public string? Summary { get; set; }
    public ProfileSource Source { get; set; }
}

public sealed class CandidateEducation : IOrgScoped
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid CandidateId { get; set; }
    public required string Level { get; set; }
    public string? Degree { get; set; }
    public string? Field { get; set; }
    public string? Institution { get; set; }
    public int? GraduationYear { get; set; }
    public ProfileSource Source { get; set; }
}

public sealed class CandidateLanguage : IOrgScoped
{
    public Guid OrgId { get; set; }
    public Guid CandidateId { get; set; }
    public required string Language { get; set; }
    public required string Proficiency { get; set; }
    public ProfileSource Source { get; set; }
}

public sealed class CandidateCertification : IOrgScoped
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid CandidateId { get; set; }
    public required string Name { get; set; }
    public string? Issuer { get; set; }
    public int? Year { get; set; }
    public ProfileSource Source { get; set; }
}
