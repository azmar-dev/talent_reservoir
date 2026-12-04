using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalentReservoir.Domain.Candidates;

/// <summary>
/// A validated <c>cv_extraction.v1</c> answer as typed data (schemas/cv_extraction.v1.json). Model output: every
/// string is cut to a sane length on load, and nothing here is ever treated as an instruction.
/// </summary>
public sealed class CvProfile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string? FullName { get; set; }
    public string? LanguageOfCv { get; set; }
    public string? Headline { get; set; }
    public string? Summary { get; set; }
    public List<string> TargetRoles { get; set; } = [];
    public decimal? TotalYearsExperience { get; set; }
    public CvLocation? Location { get; set; }
    public List<CvExperience> Experience { get; set; } = [];
    public List<CvEducation> Education { get; set; } = [];
    public List<CvSkill> Skills { get; set; } = [];
    public List<CvLanguage> Languages { get; set; } = [];
    public List<CvCertification> Certifications { get; set; } = [];
    public List<string> LinksPresent { get; set; } = [];
    public List<string> ExtractionWarnings { get; set; } = [];

    public static CvProfile FromJson(string json) => (JsonSerializer.Deserialize<CvProfile>(json, Json) ?? new CvProfile()).Clean();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Every free-text value (not enums or numbers), for redaction and filtering before a prompt.</summary>
    public void MapStrings(Func<string, string> map)
    {
        string? M(string? s) => s is null ? null : map(s);
        FullName = M(FullName);
        Headline = M(Headline);
        Summary = M(Summary);
        TargetRoles = [.. TargetRoles.Select(map)];
        if (Location is { } loc) (loc.City, loc.Country) = (M(loc.City), M(loc.Country));
        foreach (var e in Experience)
        {
            e.Title = map(e.Title);
            e.TitleNormalized = map(e.TitleNormalized);
            e.Company = M(e.Company);
            e.Industry = M(e.Industry);
            e.Summary = map(e.Summary);
        }
        foreach (var e in Education) (e.Degree, e.Field, e.Institution) = (M(e.Degree), M(e.Field), M(e.Institution));
        foreach (var s in Skills) s.Name = map(s.Name);
        foreach (var lang in Languages) lang.Language = map(lang.Language);
        foreach (var c in Certifications) (c.Name, c.Issuer) = (map(c.Name), M(c.Issuer));
        ExtractionWarnings = [.. ExtractionWarnings.Select(map)];
    }

    /// <summary>All free-text values, joined: what evidence may quote.</summary>
    public string FreeText()
    {
        var parts = new List<string>();
        Clone().MapStrings(s =>
        {
            parts.Add(s);
            return s;
        });
        return string.Join('\n', parts);
    }

    public CvProfile Clone() => FromJson(ToJson());

    private CvProfile Clean()
    {
        FullName = Cut(FullName, 200);
        LanguageOfCv = Cut(LanguageOfCv, 8);
        Headline = Cut(Headline, 140);
        Summary = Cut(Summary, 800);
        TargetRoles = [.. (TargetRoles ?? []).Select(r => Cut(r, 120)!).Where(r => r.Length > 0).Take(5)];
        if (TotalYearsExperience is < 0 or > 60) TotalYearsExperience = null;
        Location ??= new CvLocation();
        Location.City = Cut(Location.City, 120);
        Location.Country = Cut(Location.Country, 120);
        Experience = [.. (Experience ?? []).Take(30)];
        foreach (var e in Experience)
        {
            e.Title = Cut(e.Title, 200) ?? "";
            e.TitleNormalized = Cut(e.TitleNormalized, 120)?.ToLowerInvariant() ?? "";
            e.Company = Cut(e.Company, 200);
            e.Industry = Cut(e.Industry, 120);
            e.Seniority = Cut(e.Seniority, 20);
            e.Start = Cut(e.Start, 7);
            e.End = Cut(e.End, 7);
            e.Summary = Cut(e.Summary, 600) ?? "";
        }
        Education = [.. (Education ?? []).Take(10)];
        foreach (var e in Education)
        {
            e.Level = Cut(e.Level, 12) ?? "Other";
            e.Degree = Cut(e.Degree, 200);
            e.Field = Cut(e.Field, 200);
            e.Institution = Cut(e.Institution, 200);
        }
        Skills = [.. (Skills ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Name)).Take(80)];
        foreach (var s in Skills)
        {
            s.Name = Cut(s.Name, 100)!;
            if (s.Years is < 0 or > 60) s.Years = null;
        }
        Languages = [.. (Languages ?? []).Where(l => !string.IsNullOrWhiteSpace(l.Language)).Take(10)];
        foreach (var l in Languages) l.Language = Cut(l.Language, 60)!;
        Certifications = [.. (Certifications ?? []).Where(c => !string.IsNullOrWhiteSpace(c.Name)).Take(30)];
        foreach (var c in Certifications)
        {
            c.Name = Cut(c.Name, 200)!;
            c.Issuer = Cut(c.Issuer, 200);
        }
        LinksPresent = [.. (LinksPresent ?? []).Take(10)];
        ExtractionWarnings = [.. (ExtractionWarnings ?? []).Select(w => Cut(w, 200)!).Take(10)];
        return this;
    }

    private static string? Cut(string? value, int max)
    {
        if (value is null) return null;
        var v = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return v.Length <= max ? v : v[..max];
    }

    /// <summary>Education levels lowest to highest ("Other" and "None" rank lowest).</summary>
    public static int EducationRank(string? level) => level switch
    {
        "HighSchool" => 1,
        "Diploma" => 2,
        "Bachelor" => 3,
        "Master" => 4,
        "PhD" => 5,
        _ => 0,
    };

    public static int LanguageRank(string? proficiency) => proficiency switch
    {
        "Basic" => 1,
        "Intermediate" => 2,
        "Professional" => 3,
        "Fluent" => 4,
        "Native" => 5,
        _ => 0,
    };

    public EducationLevel? HighestEducation() => Education.Select(e => e.Level).OrderByDescending(EducationRank).FirstOrDefault() switch
    {
        "HighSchool" => EducationLevel.HighSchool,
        "Diploma" => EducationLevel.Diploma,
        "Bachelor" => EducationLevel.Bachelor,
        "Master" => EducationLevel.Master,
        "PhD" => EducationLevel.PhD,
        "None" => EducationLevel.None,
        _ => null,
    };
}

public sealed class CvLocation
{
    public string? City { get; set; }
    public string? Country { get; set; }
}

public sealed class CvExperience
{
    public string Title { get; set; } = "";
    public string TitleNormalized { get; set; } = "";
    public string? Seniority { get; set; }
    public string? Company { get; set; }
    public string? Industry { get; set; }
    public string? Start { get; set; }
    public string? End { get; set; }
    public bool IsCurrent { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class CvEducation
{
    public string Level { get; set; } = "Other";
    public string? Degree { get; set; }
    public string? Field { get; set; }
    public string? Institution { get; set; }
    public int? GraduationYear { get; set; }
}

public sealed class CvSkill
{
    public string Name { get; set; } = "";
    public string Category { get; set; } = "other";
    public decimal? Years { get; set; }
}

public sealed class CvLanguage
{
    public string Language { get; set; } = "";
    public string Proficiency { get; set; } = "Unknown";
}

public sealed class CvCertification
{
    public string Name { get; set; } = "";
    public string? Issuer { get; set; }
    public int? Year { get; set; }
}
