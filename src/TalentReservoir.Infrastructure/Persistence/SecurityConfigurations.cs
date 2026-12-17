using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> b)
    {
        b.ToTable("users");
        b.Property(x => x.Email).HasColumnType("citext").HasMaxLength(256);
        b.Property(x => x.UserName).HasColumnType("citext").HasMaxLength(256);
        b.HasIndex(x => x.NormalizedEmail).IsUnique();
        b.Property(x => x.DisplayName).HasMaxLength(120).IsRequired();
        b.Property(x => x.TimeZone).HasMaxLength(64);
        b.Property(x => x.PhoneNumber).HasMaxLength(32);
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        b.HasIndex(x => x.OrgId);
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class AppRoleConfiguration : IEntityTypeConfiguration<AppRole>
{
    // Fixed ids so the seed is stable across migrations.
    public static readonly AppRole[] Seed =
    [
        new(Guid.Parse("0193a000-0000-7000-8000-000000000001"), Roles.Admin),
        new(Guid.Parse("0193a000-0000-7000-8000-000000000002"), Roles.Recruiter),
        new(Guid.Parse("0193a000-0000-7000-8000-000000000003"), Roles.HiringManager),
    ];

    public void Configure(EntityTypeBuilder<AppRole> b)
    {
        b.ToTable("roles");
        b.HasData(Seed);
    }
}

internal sealed class IdentityTableNames :
    IEntityTypeConfiguration<IdentityUserRole<Guid>>, IEntityTypeConfiguration<IdentityUserClaim<Guid>>,
    IEntityTypeConfiguration<IdentityUserLogin<Guid>>, IEntityTypeConfiguration<IdentityUserToken<Guid>>,
    IEntityTypeConfiguration<IdentityRoleClaim<Guid>>
{
    public void Configure(EntityTypeBuilder<IdentityUserRole<Guid>> b) => b.ToTable("user_roles");
    public void Configure(EntityTypeBuilder<IdentityUserClaim<Guid>> b) => b.ToTable("user_claims");
    public void Configure(EntityTypeBuilder<IdentityUserLogin<Guid>> b) => b.ToTable("user_logins");
    public void Configure(EntityTypeBuilder<IdentityUserToken<Guid>> b) => b.ToTable("user_tokens");
    public void Configure(EntityTypeBuilder<IdentityRoleClaim<Guid>> b) => b.ToTable("role_claims");
}

internal sealed class UserSessionConfiguration : IEntityTypeConfiguration<UserSession>
{
    public void Configure(EntityTypeBuilder<UserSession> b)
    {
        b.ToTable("user_sessions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Ip).HasMaxLength(64);
        b.Property(x => x.UserAgent).HasMaxLength(300);
        b.Property(x => x.RevokedReason).HasMaxLength(64);
        b.HasIndex(x => new { x.UserId, x.RevokedAt });
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class AuditEntryConfiguration : IEntityTypeConfiguration<AuditEntry>
{
    public void Configure(EntityTypeBuilder<AuditEntry> b)
    {
        b.ToTable("audit_log");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Action).HasMaxLength(64).IsRequired();
        b.Property(x => x.EntityType).HasMaxLength(64);
        b.Property(x => x.EntityId).HasMaxLength(64);
        b.Property(x => x.Ip).HasMaxLength(64);
        b.Property(x => x.DetailsJson).HasColumnName("details").HasColumnType("jsonb");
        b.HasIndex(x => new { x.OrgId, x.At }).IsDescending(false, true);
        b.HasIndex(x => new { x.EntityType, x.EntityId });
    }
}

internal sealed class UserInviteConfiguration : IEntityTypeConfiguration<UserInvite>
{
    public void Configure(EntityTypeBuilder<UserInvite> b)
    {
        b.ToTable("user_invites");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Email).HasColumnType("citext").HasMaxLength(256).IsRequired();
        b.Property(x => x.Role).HasMaxLength(32).IsRequired();
        b.Property(x => x.DisplayName).HasMaxLength(120);
        b.HasIndex(x => x.TokenHash).IsUnique();
        b.HasIndex(x => new { x.OrgId, x.Email });
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class SystemEmailConfiguration : IEntityTypeConfiguration<SystemEmail>
{
    public void Configure(EntityTypeBuilder<SystemEmail> b)
    {
        b.ToTable("system_emails");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Kind).HasMaxLength(32).IsRequired();
        b.Property(x => x.ToAddress).HasColumnType("citext").HasMaxLength(256).IsRequired();
        b.Property(x => x.Subject).HasMaxLength(300).IsRequired();
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.LastError).HasMaxLength(500);
        b.HasIndex(x => x.NextAttemptAt).HasFilter("status = 'Pending'");
    }
}

internal sealed class EmailSettingsConfiguration : IEntityTypeConfiguration<EmailSettings>
{
    public void Configure(EntityTypeBuilder<EmailSettings> b)
    {
        b.ToTable("email_settings");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Transport).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.FromAddress).HasMaxLength(EmailSettings.MaxAddressLength);
        b.Property(x => x.GraphTenantId).HasMaxLength(EmailSettings.MaxIdLength);
        b.Property(x => x.GraphClientId).HasMaxLength(EmailSettings.MaxIdLength);
        b.Property(x => x.SmtpHost).HasMaxLength(EmailSettings.MaxHostLength);
        b.Property(x => x.SmtpSecurity).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.SmtpUsername).HasMaxLength(EmailSettings.MaxUsernameLength);
        b.Property(x => x.TestStatus).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.TestMessage).HasMaxLength(EmailSettings.MaxMessageLength);
        b.HasIndex(x => x.OrgId).IsUnique(); // one row per org
        b.HasIndex(x => x.TestRequestedAt).HasFilter("test_status = 'Pending'");
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
    }
}
