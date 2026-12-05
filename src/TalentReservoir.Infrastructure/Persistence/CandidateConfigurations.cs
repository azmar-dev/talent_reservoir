using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class CandidateConfiguration : IEntityTypeConfiguration<Candidate>
{
    public void Configure(EntityTypeBuilder<Candidate> b)
    {
        b.ToTable("candidates");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasAlternateKey(x => new { x.OrgId, x.Id });
        b.Property(x => x.Code).IsRequired().HasMaxLength(20);
        b.HasIndex(x => new { x.OrgId, x.Code }).IsUnique();
        b.Property(x => x.FullName).HasMaxLength(Candidate.MaxNameLength);
        b.HasIndex(x => x.FullName).HasMethod("gin").HasOperators("gin_trgm_ops");
        b.Property(x => x.PrimaryEmail).HasColumnType("citext").HasMaxLength(CandidateIdentifier.MaxValueLength);
        b.HasIndex(x => new { x.OrgId, x.PrimaryEmail });
        b.Property(x => x.PrimaryPhoneE164).HasMaxLength(20);
        b.HasIndex(x => new { x.OrgId, x.PrimaryPhoneE164 });
        b.Property(x => x.LocationCity).HasMaxLength(120);
        b.Property(x => x.LocationCountry).HasMaxLength(120);
        b.Property(x => x.Headline).HasMaxLength(300);
        b.Property(x => x.YearsExperience).HasPrecision(4, 1);
        b.Property(x => x.HighestEducationLevel).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
        b.HasOne<CvDocument>().WithMany().HasForeignKey(x => new { x.OrgId, x.PrimaryDocumentId }).HasPrincipalKey(d => new { d.OrgId, d.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.MergedIntoId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.OrgId, x.LastSeenAt }).IsDescending(false, true);
        b.Property(x => x.ManualFields).HasDefaultValueSql("'{}'::text[]");
    }
}

internal sealed class CandidateNoteConfiguration : IEntityTypeConfiguration<CandidateNote>
{
    public void Configure(EntityTypeBuilder<CandidateNote> b)
    {
        b.ToTable("candidate_notes");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Body).HasMaxLength(CandidateNote.MaxBodyLength);
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Identity.AppUser>().WithMany().HasForeignKey(x => new { x.OrgId, x.AuthorId }).HasPrincipalKey(u => new { u.OrgId, u.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.OrgId, x.CandidateId, x.CreatedAt });
    }
}

internal sealed class CandidateIdentifierConfiguration : IEntityTypeConfiguration<CandidateIdentifier>
{
    public void Configure(EntityTypeBuilder<CandidateIdentifier> b)
    {
        b.ToTable("candidate_identifiers");
        b.HasKey(x => new { x.OrgId, x.Kind, x.ValueNormalized }); // one identifier belongs to one candidate (doc 02)
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(10);
        b.Property(x => x.ValueNormalized).HasMaxLength(CandidateIdentifier.MaxValueLength);
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<CvDocument>().WithMany().HasForeignKey(x => new { x.OrgId, x.SourceDocumentId }).HasPrincipalKey(d => new { d.OrgId, d.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.CandidateId);
    }
}

internal sealed class CandidateConflictConfiguration : IEntityTypeConfiguration<CandidateConflict>
{
    public void Configure(EntityTypeBuilder<CandidateConflict> b)
    {
        b.ToTable("candidate_conflicts");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<CvDocument>().WithMany().HasForeignKey(x => new { x.OrgId, x.DocumentId }).HasPrincipalKey(d => new { d.OrgId, d.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateAId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateBId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Reason).IsRequired().HasMaxLength(40);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(10);
        // Re-running resolution does not add the same conflict twice (rule 10).
        b.HasIndex(x => new { x.OrgId, x.DocumentId, x.CandidateAId, x.CandidateBId }).IsUnique();
        b.HasIndex(x => new { x.OrgId, x.Status, x.CreatedAt });
    }
}

internal sealed class CandidateCodeSequenceConfiguration : IEntityTypeConfiguration<CandidateCodeSequence>
{
    public void Configure(EntityTypeBuilder<CandidateCodeSequence> b)
    {
        b.ToTable("candidate_code_sequences");
        b.HasKey(x => x.OrgId);
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class JobApplicationConfiguration : IEntityTypeConfiguration<JobApplication>
{
    public void Configure(EntityTypeBuilder<JobApplication> b)
    {
        b.ToTable("applications");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasAlternateKey(x => new { x.OrgId, x.Id });
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Job>().WithMany().HasForeignKey(x => new { x.OrgId, x.JobId }).HasPrincipalKey(j => new { j.OrgId, j.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<CvDocument>().WithMany().HasForeignKey(x => new { x.OrgId, x.DocumentId }).HasPrincipalKey(d => new { d.OrgId, d.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<MailMessage>().WithMany().HasForeignKey(x => new { x.OrgId, x.MessageId }).HasPrincipalKey(m => new { m.OrgId, m.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Attribution).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.Stage).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.SuggestedStage).HasConversion<string>().HasMaxLength(12);
        // Same CV to the same job again = the same application; NULLS NOT DISTINCT for unassigned ones (doc 02).
        b.HasIndex(x => new { x.OrgId, x.CandidateId, x.JobId, x.DocumentId }).IsUnique().AreNullsDistinct(false)
            .HasDatabaseName("ux_applications_candidate_job_document");
        b.HasIndex(x => new { x.OrgId, x.CandidateId, x.ReceivedAt }).IsDescending(false, false, true);
        b.HasIndex(x => new { x.OrgId, x.JobId, x.ReceivedAt }).IsDescending(false, false, true);
        b.HasIndex(x => new { x.OrgId, x.JobId, x.FitScore }).IsDescending(false, false, true);
        b.Property(x => x.FitBreakdownJson).HasColumnName("fit_breakdown").HasColumnType("jsonb");
        // Postgres' row version: a score saved over a concurrent manual override fails instead of losing it.
        b.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
        b.Property(x => x.ScoredModel).HasMaxLength(100);
        b.Property(x => x.ScoredPromptVersion).HasMaxLength(40);
        b.HasOne<Job>().WithMany().HasForeignKey(x => new { x.OrgId, x.SuggestedJobId }).HasPrincipalKey(j => new { j.OrgId, j.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.AttributionModel).HasMaxLength(100);
        b.Property(x => x.AttributionPromptVersion).HasMaxLength(40);
        b.Property(x => x.AttributionReason).HasMaxLength(JobApplication.MaxAttributionReasonLength);
    }
}

internal sealed class ApplicationMessageConfiguration : IEntityTypeConfiguration<ApplicationMessage>
{
    public void Configure(EntityTypeBuilder<ApplicationMessage> b)
    {
        b.ToTable("application_messages");
        b.HasKey(x => new { x.ApplicationId, x.MessageId });
        b.HasOne<JobApplication>().WithMany().HasForeignKey(x => new { x.OrgId, x.ApplicationId }).HasPrincipalKey(a => new { a.OrgId, a.Id })
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne<MailMessage>().WithMany().HasForeignKey(x => new { x.OrgId, x.MessageId }).HasPrincipalKey(m => new { m.OrgId, m.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.OrgId, x.MessageId });
    }
}

internal sealed class CvDocumentFileConfiguration : IEntityTypeConfiguration<CvDocumentFile>
{
    public void Configure(EntityTypeBuilder<CvDocumentFile> b)
    {
        b.ToTable("cv_document_files");
        b.HasKey(x => new { x.OrgId, x.FileSha256 }); // a file belongs to one document
        b.HasOne<CvDocument>().WithMany().HasForeignKey(x => new { x.OrgId, x.DocumentId }).HasPrincipalKey(d => new { d.OrgId, d.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StoredFile>().WithMany().HasForeignKey(x => new { x.OrgId, x.FileSha256 }).HasPrincipalKey(f => new { f.OrgId, f.Sha256 })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.DocumentId);
    }
}

internal sealed class SearchOutboxEntryConfiguration : IEntityTypeConfiguration<SearchOutboxEntry>
{
    public void Configure(EntityTypeBuilder<SearchOutboxEntry> b)
    {
        b.ToTable("search_outbox");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).UseIdentityAlwaysColumn();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Entity).IsRequired().HasMaxLength(20);
        b.Property(x => x.Op).HasConversion<string>().HasMaxLength(8);
    }
}

internal sealed class SkillConfiguration : IEntityTypeConfiguration<Skill>
{
    public void Configure(EntityTypeBuilder<Skill> b)
    {
        b.ToTable("skills");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasAlternateKey(x => new { x.OrgId, x.Id });
        b.Property(x => x.Name).IsRequired().HasColumnType("citext").HasMaxLength(Skill.MaxNameLength);
        b.HasIndex(x => new { x.OrgId, x.Name }).IsUnique();
        b.HasIndex(x => x.Name).HasMethod("gin").HasOperators("gin_trgm_ops");
        b.HasOne<Skill>().WithMany().HasForeignKey(x => new { x.OrgId, x.CanonicalId }).HasPrincipalKey(s => new { s.OrgId, s.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class CandidateSkillConfiguration : IEntityTypeConfiguration<CandidateSkill>
{
    public void Configure(EntityTypeBuilder<CandidateSkill> b)
    {
        b.ToTable("candidate_skills");
        b.HasKey(x => new { x.CandidateId, x.SkillId });
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Skill>().WithMany().HasForeignKey(x => new { x.OrgId, x.SkillId }).HasPrincipalKey(s => new { s.OrgId, s.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Years).HasPrecision(4, 1);
        b.Property(x => x.Level).HasMaxLength(20);
        b.Property(x => x.Source).HasConversion<string>().HasMaxLength(8);
        b.HasIndex(x => new { x.OrgId, x.SkillId });
    }
}

internal sealed class CandidateExperienceConfiguration : IEntityTypeConfiguration<CandidateExperience>
{
    public void Configure(EntityTypeBuilder<CandidateExperience> b)
    {
        b.ToTable("candidate_experience");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);
        b.Property(x => x.Title).HasMaxLength(200);
        b.Property(x => x.TitleNormalized).HasMaxLength(120);
        b.Property(x => x.Company).HasMaxLength(200);
        b.Property(x => x.Industry).HasMaxLength(120);
        b.Property(x => x.Seniority).HasMaxLength(20);
        b.Property(x => x.StartDate).HasMaxLength(7);
        b.Property(x => x.EndDate).HasMaxLength(7);
        b.Property(x => x.Summary).HasMaxLength(600);
        b.Property(x => x.Source).HasConversion<string>().HasMaxLength(8);
        b.HasIndex(x => new { x.OrgId, x.CandidateId });
        b.HasIndex(x => new { x.OrgId, x.TitleNormalized });
    }
}

internal sealed class CandidateEducationConfiguration : IEntityTypeConfiguration<CandidateEducation>
{
    public void Configure(EntityTypeBuilder<CandidateEducation> b)
    {
        b.ToTable("candidate_education");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);
        b.Property(x => x.Level).HasMaxLength(12);
        b.Property(x => x.Degree).HasMaxLength(200);
        b.Property(x => x.Field).HasMaxLength(200);
        b.Property(x => x.Institution).HasMaxLength(200);
        b.Property(x => x.Source).HasConversion<string>().HasMaxLength(8);
        b.HasIndex(x => new { x.OrgId, x.CandidateId });
    }
}

internal sealed class CandidateLanguageConfiguration : IEntityTypeConfiguration<CandidateLanguage>
{
    public void Configure(EntityTypeBuilder<CandidateLanguage> b)
    {
        b.ToTable("candidate_languages");
        b.HasKey(x => new { x.CandidateId, x.Language });
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);
        b.Property(x => x.Language).HasMaxLength(60);
        b.Property(x => x.Proficiency).HasMaxLength(12);
        b.Property(x => x.Source).HasConversion<string>().HasMaxLength(8);
    }
}

internal sealed class CandidateCertificationConfiguration : IEntityTypeConfiguration<CandidateCertification>
{
    public void Configure(EntityTypeBuilder<CandidateCertification> b)
    {
        b.ToTable("candidate_certifications");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId }).HasPrincipalKey(c => new { c.OrgId, c.Id })
            .OnDelete(DeleteBehavior.Cascade);
        b.Property(x => x.Name).HasMaxLength(200);
        b.Property(x => x.Issuer).HasMaxLength(200);
        b.Property(x => x.Source).HasConversion<string>().HasMaxLength(8);
        b.HasIndex(x => new { x.OrgId, x.CandidateId });
    }
}

internal sealed class ErasureEntryConfiguration : IEntityTypeConfiguration<ErasureEntry>
{
    public void Configure(EntityTypeBuilder<ErasureEntry> b)
    {
        b.ToTable("erasure_log");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.CandidateIds).HasColumnType("uuid[]");
        b.Property(x => x.CandidateCodes).HasColumnType("text[]");
        b.Property(x => x.FileSha256s).HasColumnName("file_sha256s").HasColumnType("bytea[]");
        b.Property(x => x.MessageIds).HasColumnType("uuid[]");
        b.Property(x => x.MessageKeys).HasColumnType("bytea[]");
        b.HasIndex(x => new { x.OrgId, x.ErasedAt });
    }
}

internal sealed class ErasedMessageConfiguration : IEntityTypeConfiguration<ErasedMessage>
{
    public void Configure(EntityTypeBuilder<ErasedMessage> b)
    {
        b.ToTable("erased_messages");
        b.HasKey(x => new { x.OrgId, x.Key });
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
    }
}
