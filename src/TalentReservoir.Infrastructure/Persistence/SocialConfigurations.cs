using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class SocialAccountConfiguration : IEntityTypeConfiguration<SocialAccount>
{
    public void Configure(EntityTypeBuilder<SocialAccount> b)
    {
        b.ToTable("social_accounts");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Channel).HasConversion<string>().HasMaxLength(10);
        b.HasIndex(x => new { x.OrgId, x.Channel }).IsUnique(); // one Page per channel and org (ADR 0017)
        b.Property(x => x.AppId).HasMaxLength(SocialAccount.MaxAppIdLength);
        b.Property(x => x.ExternalId).HasMaxLength(SocialAccount.MaxExternalIdLength);
        b.Property(x => x.DisplayName).HasMaxLength(SocialAccount.MaxNameLength);
        b.Property(x => x.PageUrl).HasMaxLength(SocialAccount.MaxUrlLength);
        b.Property(x => x.Capability).HasConversion<string>().HasMaxLength(14);
        b.Property(x => x.ConnectState).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.PageChoicesJson).HasColumnType("jsonb");
        b.Property(x => x.LastError).HasMaxLength(SocialAccount.MaxErrorLength);
    }
}

internal sealed class JobPostConfiguration : IEntityTypeConfiguration<JobPost>
{
    public void Configure(EntityTypeBuilder<JobPost> b)
    {
        b.ToTable("job_posts");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Job>().WithMany().HasForeignKey(x => new { x.OrgId, x.JobId }).HasPrincipalKey(j => new { j.OrgId, j.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.JobId, x.CreatedAt });
        // Postgres' row version: two people publishing (or publish vs. mark as posted) cannot both win (ADR 0017 §3).
        b.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
        b.Property(x => x.Channel).HasConversion<string>().HasMaxLength(10);
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.Language).IsRequired().HasMaxLength(3);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(14);
        b.Property(x => x.Content).IsRequired().HasMaxLength(PostRules.MaxChars(SocialChannel.LinkedIn) * 2);
        b.Property(x => x.TextStatus).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.ImageStatus).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.ImageKey).HasMaxLength(300);
        b.Property(x => x.TextModel).HasMaxLength(100);
        b.Property(x => x.TextPromptVersion).HasMaxLength(40);
        b.Property(x => x.ExternalId).HasMaxLength(200);
        b.Property(x => x.ExternalUrl).HasMaxLength(SocialAccount.MaxUrlLength);
        b.Property(x => x.Error).HasMaxLength(JobPost.MaxErrorLength);
        b.Property(x => x.TextError).HasMaxLength(JobPost.MaxErrorLength);
        b.HasIndex(x => x.ScheduledAt).HasFilter("status = 'Scheduled'"); // the Worker's due-post scan
    }
}

internal sealed class CardPreviewConfiguration : IEntityTypeConfiguration<CardPreview>
{
    public void Configure(EntityTypeBuilder<CardPreview> b)
    {
        b.ToTable("card_previews");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => new { x.OrgId, x.RequestedBy }).HasPrincipalKey(u => new { u.OrgId, u.Id }).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.RequestedBy, x.CreatedAt }); // the hourly limit
        b.Property(x => x.Language).IsRequired().HasMaxLength(3);
        b.Property(x => x.DesignJson).IsRequired().HasColumnType("jsonb");
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.Error).HasMaxLength(CardPreview.MaxErrorLength);
    }
}
