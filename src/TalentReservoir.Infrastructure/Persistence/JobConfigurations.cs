using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class JobConfiguration : IEntityTypeConfiguration<Job>
{
    public void Configure(EntityTypeBuilder<Job> b)
    {
        b.ToTable("jobs", t =>
        {
            t.HasCheckConstraint("ck_jobs_dates", "closes_at IS NULL OR opens_at IS NULL OR closes_at >= opens_at");
            t.HasCheckConstraint("ck_jobs_legacy_status", "is_legacy = (status = 'Legacy' OR (status = 'Archived' AND is_legacy))");
            t.HasCheckConstraint("ck_jobs_code_seq", "code_seq BETWEEN 1 AND 999999 AND code_year BETWEEN 2000 AND 2099");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Code).IsRequired().HasMaxLength(24);
        b.Property(x => x.CodePrefix).IsRequired().HasMaxLength(6);
        b.HasIndex(x => new { x.OrgId, x.Code }).IsUnique();
        // Each prefix numbers its own jobs (ADR 0026): prefix, year and sequence identify a job.
        b.HasIndex(x => new { x.OrgId, x.CodePrefix, x.CodeYear, x.CodeSeq }).IsUnique();
        b.HasIndex(x => new { x.OrgId, x.CodeYear, x.CodeSeq }); // finding a code whose prefix was mistyped
        b.HasOne<Company>().WithMany().HasForeignKey(x => new { x.OrgId, x.CompanyId }).HasPrincipalKey(c => new { c.OrgId, c.Id }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Title).IsRequired().HasMaxLength(200);
        b.HasIndex(x => x.Title).HasMethod("gin").HasOperators("gin_trgm_ops");
        b.Property(x => x.Department).HasMaxLength(100);
        b.Property(x => x.Location).HasMaxLength(100);
        b.Property(x => x.EmploymentType).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.Seniority).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.DescriptionMd).HasMaxLength(20_000);
        b.Property(x => x.RequirementsMd).HasMaxLength(20_000);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
        b.HasIndex(x => new { x.OrgId, x.Status });
        b.Property(x => x.LegacyAliases).HasColumnType("text[]").HasDefaultValueSql("'{}'::text[]");
        b.Property(x => x.RubricJson).HasColumnName("rubric").HasColumnType("jsonb").HasDefaultValueSql("'{\"version\":1,\"criteria\":[],\"knockout\":[]}'::jsonb");
        b.Property(x => x.RubricVersion).HasDefaultValue(1); // a rubric save names the version it edited (conditional UPDATE)
        b.HasAlternateKey(x => new { x.OrgId, x.Id }); // target of same-org composite foreign keys
    }
}

internal sealed class JobCodeSequenceConfiguration : IEntityTypeConfiguration<JobCodeSequence>
{
    public void Configure(EntityTypeBuilder<JobCodeSequence> b)
    {
        b.ToTable("job_code_sequences");
        b.HasKey(x => new { x.OrgId, x.Prefix, x.Year });
        b.Property(x => x.Prefix).HasMaxLength(6);
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class UserJobAccessConfiguration : IEntityTypeConfiguration<UserJobAccess>
{
    public void Configure(EntityTypeBuilder<UserJobAccess> b)
    {
        b.ToTable("user_job_access");
        b.HasKey(x => new { x.UserId, x.JobId });
        // Composite keys: a grant can only link a user and a job of its own organization (review L3).
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => new { x.OrgId, x.UserId }).HasPrincipalKey(u => new { u.OrgId, u.Id }).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Job>().WithMany().HasForeignKey(x => new { x.OrgId, x.JobId }).HasPrincipalKey(j => new { j.OrgId, j.Id }).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => x.JobId);
    }
}

internal sealed class JobTextDraftConfiguration : IEntityTypeConfiguration<JobTextDraft>
{
    public void Configure(EntityTypeBuilder<JobTextDraft> b)
    {
        b.ToTable("job_text_drafts");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => new { x.OrgId, x.RequestedBy }).HasPrincipalKey(u => new { u.OrgId, u.Id }).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.RequestedBy, x.CreatedAt }); // the hourly limit
        // At most one pending draft per person (review M2); the API supersedes an older one in the same transaction.
        b.HasIndex(x => new { x.OrgId, x.RequestedBy }).IsUnique().HasFilter("status = 'Pending'").HasDatabaseName("ux_job_text_drafts_one_pending");
        b.Property(x => x.Language).IsRequired().HasMaxLength(3);
        b.Property(x => x.Title).IsRequired().HasMaxLength(200);
        b.Property(x => x.Department).HasMaxLength(100);
        b.Property(x => x.Location).HasMaxLength(100);
        b.Property(x => x.EmploymentType).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.Seniority).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.DescriptionMd).HasMaxLength(JobTextDraft.MaxDescriptionLength);
        b.Property(x => x.RequirementsMd).HasMaxLength(JobTextDraft.MaxRequirementsLength);
        b.Property(x => x.Model).HasMaxLength(100);
        b.Property(x => x.PromptVersion).HasMaxLength(40);
        b.Property(x => x.Error).HasMaxLength(JobTextDraft.MaxErrorLength);
    }
}

internal sealed class CompanyConfiguration : IEntityTypeConfiguration<Company>
{
    public void Configure(EntityTypeBuilder<Company> b)
    {
        b.ToTable("companies", t => t.HasCheckConstraint("ck_companies_prefix", "job_code_prefix ~ '^[A-Z]{2,6}$'"));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasAlternateKey(x => new { x.OrgId, x.Id }); // same-org foreign keys from jobs, media, social accounts and users
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Name).IsRequired().HasMaxLength(Company.MaxNameLength);
        b.HasIndex(x => new { x.OrgId, x.Name }).IsUnique();
        b.Property(x => x.JobCodePrefix).IsRequired().HasMaxLength(6);
        b.HasIndex(x => new { x.OrgId, x.JobCodePrefix }).IsUnique();
        b.Property(x => x.SettingsJson).HasColumnName("settings").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
    }
}
