using System.Globalization;
using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Candidates;

public enum CandidateStatus { Active, DoNotContact, Hired, Blacklisted }

public enum EducationLevel { None, HighSchool, Diploma, Bachelor, Master, PhD }

/// <summary>
/// A person in the reservoir (doc 02 §Candidates). Kept forever (rule 13); duplicates are soft-merged through
/// <see cref="MergedIntoId"/>. Name and profile fields come from LLM extraction (Phase 6); contact fields from local,
/// deterministic extraction (doc 04 §3).
/// </summary>
public sealed class Candidate : IOrgScoped
{
    public const int MaxNameLength = 200;
    public const int MaxTagLength = 60;
    public const int MaxTags = 50;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public required string Code { get; set; }
    public int CodeSeq { get; set; }
    public string? FullName { get; set; }
    public string? PrimaryEmail { get; set; }
    public string? PrimaryPhoneE164 { get; set; }
    public string? LocationCity { get; set; }
    public string? LocationCountry { get; set; }
    public string? Headline { get; set; }
    public decimal? YearsExperience { get; set; }
    public EducationLevel? HighestEducationLevel { get; set; }
    public Guid? PrimaryDocumentId { get; set; }

    /// <summary>The primary document's <c>general_quality_score</c>, cached for reservoir sorting (doc 04 §5).</summary>
    public short? GeneralQualityScore { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public int TimesReceived { get; set; }
    public CandidateStatus Status { get; set; } = CandidateStatus.Active;
    public string? NotesMd { get; set; }
    public string[] Tags { get; set; } = [];

    /// <summary>Distinct jobs across the candidate's applications ("jobs aimed", doc 02), cached.</summary>
    public Guid[] JobIds { get; set; } = [];
    public Guid? MergedIntoId { get; set; }
    /// <summary>Header fields a person edited (<see cref="ManualField"/> names). Re-extraction never overwrites them
    /// (doc 08: edits are <c>source = Manual</c>; ADR 0014).</summary>
    public string[] ManualFields { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>"C-000123": at least six digits, more when the org outgrows them.</summary>
    public static string FormatCode(int seq) => string.Create(CultureInfo.InvariantCulture, $"C-{seq:D6}");
}

public enum IdentifierKind { Email, Phone, LinkedIn, Github }

/// <summary>A normalized contact identity, unique per org: one identifier belongs to one candidate (doc 03 §5.4).</summary>
public sealed class CandidateIdentifier : IOrgScoped
{
    public const int MaxValueLength = 320;

    public Guid OrgId { get; set; }
    public Guid CandidateId { get; set; }
    public IdentifierKind Kind { get; set; }
    public required string ValueNormalized { get; set; }

    /// <summary>The document it was found in (null when entered by hand).</summary>
    public Guid? SourceDocumentId { get; set; }

    /// <summary>Used by more than one person (an agency's address, a shared phone): set when an admin splits a document
    /// that was matched through it. Never used for matching again, and never claimed by another candidate.</summary>
    public bool Shared { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public enum ConflictStatus { Open, Merged, Dismissed }

/// <summary>A document whose identifiers point at two candidates (e.g. email → A, phone → B). Never auto-merged.</summary>
public sealed class CandidateConflict : IOrgScoped
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid CandidateAId { get; set; }
    public Guid CandidateBId { get; set; }

    /// <summary>Which identifiers disagreed, e.g. "EmailVsPhone".</summary>
    public required string Reason { get; set; }
    public ConflictStatus Status { get; set; } = ConflictStatus.Open;
    public Guid? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Next candidate number per org (like job codes, ADR 0008).</summary>
public sealed class CandidateCodeSequence
{
    public Guid OrgId { get; set; }
    public int LastSeq { get; set; }
}

/// <summary>Candidate header fields that can be edited by hand (<see cref="Candidate.ManualFields"/>).</summary>
public static class ManualField
{
    public const string FullName = "full_name";
    public const string Headline = "headline";
    public const string Location = "location";
    public const string YearsExperience = "years_experience";
    public const string EducationLevel = "education_level";
    public static readonly string[] All = [FullName, Headline, Location, YearsExperience, EducationLevel];
}

/// <summary>A note on a candidate (doc 08 Notes tab). HiringManagers may add notes for candidates of their jobs (doc 06 §6).</summary>
public sealed class CandidateNote : IOrgScoped
{
    public const int MaxBodyLength = 4000;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid CandidateId { get; set; }
    public Guid AuthorId { get; set; }
    public required string Body { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
