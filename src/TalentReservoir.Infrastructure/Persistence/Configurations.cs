using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Operations;
using TalentReservoir.Domain.Organizations;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class OrganizationConfiguration : IEntityTypeConfiguration<Organization>
{
    public void Configure(EntityTypeBuilder<Organization> b)
    {
        b.ToTable("organizations");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Name).IsRequired().HasMaxLength(200);
        b.Property(x => x.Slug).IsRequired().HasColumnType("citext").HasMaxLength(63);
        b.HasIndex(x => x.Slug).IsUnique();
        b.Property(x => x.SettingsJson).HasColumnName("settings").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
    }
}

internal sealed class ServiceHealthEntryConfiguration : IEntityTypeConfiguration<ServiceHealthEntry>
{
    public void Configure(EntityTypeBuilder<ServiceHealthEntry> b)
    {
        b.ToTable("service_health");
        b.HasKey(x => x.Name);
        b.Property(x => x.Name).HasMaxLength(64);
        b.Property(x => x.Status).IsRequired().HasMaxLength(16);
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.ReportedBy).IsRequired().HasMaxLength(128);
    }
}
