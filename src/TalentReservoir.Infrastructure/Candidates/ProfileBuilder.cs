using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Candidates;

/// <summary>
/// Rebuilds a candidate's profile rows from the primary document's validated extraction (doc 02 §Candidates):
/// rows from the LLM are replaced, Manual rows win. Also the candidate's headline, location, years, education level,
/// name and quality score. Safe to re-run (rule 10).
/// </summary>
public sealed class ProfileBuilder(AppDbContext db, CandidateLocks locks, SkillCatalog skills, CandidateRecords records, IIdGenerator ids)
{
    public async Task<bool> RebuildAsync(Guid candidateId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await locks.LockOrgAsync(ct);
        var candidate = await db.Candidates.SingleOrDefaultAsync(c => c.Id == candidateId, ct);
        if (candidate is null || candidate.MergedIntoId is not null || candidate.PrimaryDocumentId is not { } primaryId) return false;
        var document = await db.CvDocuments.AsNoTracking().SingleAsync(d => d.Id == primaryId, ct);
        if (document.ExtractionStatus != ExtractionStatus.Done || document.ExtractionJson is null) return false;
        var profile = CvProfile.FromJson(document.ExtractionJson);

        await db.CandidateExperience.Where(x => x.CandidateId == candidateId && x.Source == ProfileSource.Llm).ExecuteDeleteAsync(ct);
        await db.CandidateEducation.Where(x => x.CandidateId == candidateId && x.Source == ProfileSource.Llm).ExecuteDeleteAsync(ct);
        await db.CandidateLanguages.Where(x => x.CandidateId == candidateId && x.Source == ProfileSource.Llm).ExecuteDeleteAsync(ct);
        await db.CandidateCertifications.Where(x => x.CandidateId == candidateId && x.Source == ProfileSource.Llm).ExecuteDeleteAsync(ct);
        await db.CandidateSkills.Where(x => x.CandidateId == candidateId && x.Source == ProfileSource.Llm).ExecuteDeleteAsync(ct);

        var ordinal = 0;
        foreach (var e in profile.Experience)
        {
            db.CandidateExperience.Add(new CandidateExperience
            {
                Id = ids.NewId(), CandidateId = candidateId, Ordinal = ordinal++, Title = e.Title, TitleNormalized = e.TitleNormalized,
                Company = e.Company, Industry = e.Industry, Seniority = e.Seniority, StartDate = e.Start, EndDate = e.End,
                IsCurrent = e.IsCurrent, Summary = e.Summary, Source = ProfileSource.Llm,
            });
        }
        foreach (var e in profile.Education)
        {
            db.CandidateEducation.Add(new CandidateEducation
            {
                Id = ids.NewId(), CandidateId = candidateId, Level = e.Level, Degree = e.Degree, Field = e.Field,
                Institution = e.Institution, GraduationYear = e.GraduationYear, Source = ProfileSource.Llm,
            });
        }
        var manualLanguages = await db.CandidateLanguages.Where(x => x.CandidateId == candidateId).Select(x => x.Language).ToListAsync(ct);
        foreach (var l in profile.Languages.DistinctBy(l => l.Language, StringComparer.OrdinalIgnoreCase))
        {
            if (manualLanguages.Contains(l.Language, StringComparer.OrdinalIgnoreCase)) continue;
            db.CandidateLanguages.Add(new CandidateLanguage { CandidateId = candidateId, Language = l.Language, Proficiency = l.Proficiency, Source = ProfileSource.Llm });
        }
        foreach (var c in profile.Certifications)
            db.CandidateCertifications.Add(new CandidateCertification { Id = ids.NewId(), CandidateId = candidateId, Name = c.Name, Issuer = c.Issuer, Year = c.Year, Source = ProfileSource.Llm });

        var skillIds = await skills.ResolveAsync(profile.Skills.Select(s => s.Name), ct);
        var manualSkills = await db.CandidateSkills.Where(x => x.CandidateId == candidateId).Select(x => x.SkillId).ToListAsync(ct);
        var added = new HashSet<Guid>(manualSkills);
        foreach (var s in profile.Skills)
        {
            if (SkillCatalog.Clean(s.Name) is not { } name || !skillIds.TryGetValue(name, out var skillId) || !added.Add(skillId)) continue;
            db.CandidateSkills.Add(new CandidateSkill { CandidateId = candidateId, SkillId = skillId, Years = s.Years, Source = ProfileSource.Llm });
        }

        // Fields a person edited stay as they were (Candidate.ManualFields, ADR 0014).
        bool Auto(string field) => !candidate.ManualFields.Contains(field);
        if (Auto(ManualField.Headline)) candidate.Headline = profile.Headline;
        if (Auto(ManualField.Location)) (candidate.LocationCity, candidate.LocationCountry) = (profile.Location?.City, profile.Location?.Country);
        if (Auto(ManualField.YearsExperience)) candidate.YearsExperience = profile.TotalYearsExperience is { } y ? decimal.Round(y, 1) : null;
        if (Auto(ManualField.EducationLevel)) candidate.HighestEducationLevel = profile.HighestEducation();
        if (Auto(ManualField.FullName)) candidate.FullName = profile.FullName ?? NameHeuristic.TryGuess(document.TextContent) ?? candidate.FullName;
        candidate.GeneralQualityScore = document.GeneralQualityScore;
        await db.SaveChangesAsync(ct);
        records.Outbox(candidate.Id, SearchOp.Upsert);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
