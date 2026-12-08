using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Organizations;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class MailSourceConfiguration : IEntityTypeConfiguration<MailSource>
{
    public void Configure(EntityTypeBuilder<MailSource> b)
    {
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasAlternateKey(x => new { x.OrgId, x.Id }); // target of same-org composite foreign keys
        b.Property(x => x.Name).IsRequired().HasMaxLength(MailSource.MaxNameLength);
        b.HasIndex(x => new { x.OrgId, x.Name }).IsUnique();
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.Address).IsRequired().HasColumnType("citext").HasMaxLength(320);
        b.Property(x => x.Folder).IsRequired().HasMaxLength(MailSource.MaxFolderLength).HasDefaultValue("Inbox");
        b.Property(x => x.TenantId).HasMaxLength(253);
        b.Property(x => x.ClientId).HasMaxLength(255); // Google client ids and service-account emails are long
        b.Property(x => x.AuthMethod).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.ImapHost).HasMaxLength(MailSource.MaxHostLength);
        b.Property(x => x.ImapSecurity).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.ImapUsername).HasMaxLength(MailSource.MaxUsernameLength);
        b.Property(x => x.ImapCertificatePin).HasMaxLength(MailSource.FingerprintLength).IsFixedLength(false);
        b.Property(x => x.ImapSeenCertificate).HasMaxLength(MailSource.FingerprintLength);
        b.ToTable("mail_sources", t =>
        {
            t.HasCheckConstraint("ck_mail_sources_imap_port", "imap_port IS NULL OR imap_port BETWEEN 1 AND 65535");
            t.HasCheckConstraint("ck_mail_sources_imap", "kind <> 'Imap' OR (imap_host IS NOT NULL AND imap_port IS NOT NULL AND imap_security IS NOT NULL)");
        });
        b.Property(x => x.ConfigEncrypted).IsRequired();
        b.Property(x => x.ConfigVersion).HasDefaultValue(1).IsConcurrencyToken();
        b.Property(x => x.CredentialSummary).HasMaxLength(200);
        b.Property(x => x.SyncState).HasColumnType("jsonb");
        b.Property(x => x.Mode).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.LastError).HasMaxLength(MailSource.MaxErrorLength);
        b.Property(x => x.TestStatus).HasConversion<string>().HasMaxLength(10);
        b.Property(x => x.TestMessage).HasMaxLength(MailSource.MaxErrorLength);
        // The Worker's claim queries.
        b.HasIndex(x => x.NextSyncAt).HasFilter("enabled");
        b.HasIndex(x => x.TestRequestedAt).HasFilter("test_status = 'Pending'");
    }
}

internal sealed class MailMessageConfiguration : IEntityTypeConfiguration<MailMessage>
{
    public void Configure(EntityTypeBuilder<MailMessage> b)
    {
        b.ToTable("mail_messages");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasAlternateKey(x => new { x.OrgId, x.Id });
        // Same-org composite keys: a message can only point at its own org's source, job and first copy.
        b.HasOne<MailSource>().WithMany().HasForeignKey(x => new { x.OrgId, x.SourceId }).HasPrincipalKey(s => new { s.OrgId, s.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Job>().WithMany().HasForeignKey(x => new { x.OrgId, x.JobId }).HasPrincipalKey(j => new { j.OrgId, j.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<MailMessage>().WithMany().HasForeignKey(x => new { x.OrgId, x.DuplicateOfId }).HasPrincipalKey(m => new { m.OrgId, m.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.ProviderMessageId).IsRequired().HasMaxLength(MailMessage.MaxProviderIdLength);
        b.HasIndex(x => new { x.SourceId, x.ProviderMessageId }).IsUnique(); // re-runs are no-ops (rule 10)
        b.Property(x => x.InternetMessageId).HasMaxLength(MailMessage.MaxInternetIdLength);
        b.HasIndex(x => new { x.OrgId, x.InternetMessageId }); // same email in two mailboxes → one logical submission
        b.Property(x => x.FromAddress).HasColumnType("citext").HasMaxLength(MailMessage.MaxAddressLength);
        b.Property(x => x.FromName).HasMaxLength(MailMessage.MaxNameLength);
        b.Property(x => x.Subject).HasMaxLength(MailMessage.MaxSubjectLength);
        b.Property(x => x.BodyTextSnippet).HasMaxLength(MailMessage.MaxSnippetLength);
        b.Property(x => x.JobMatch).HasConversion<string>().HasMaxLength(10);
        b.Property(x => x.AttachmentsListed).HasDefaultValue(true);
        b.HasIndex(x => new { x.OrgId, x.ReceivedAt }).IsDescending(false, true);
        b.HasIndex(x => new { x.SourceId, x.ReceivedAt }).IsDescending(false, true);
        b.HasIndex(x => x.JobId);
        b.Property(x => x.SubjectKey).HasMaxLength(Domain.Backlog.SubjectKey.MaxLength);
        b.HasIndex(x => new { x.OrgId, x.SubjectKey }).HasFilter("is_backlog"); // backlog clusters and mapping
    }
}

internal sealed class BacklogImportConfiguration : IEntityTypeConfiguration<Domain.Backlog.BacklogImport>
{
    public void Configure(EntityTypeBuilder<Domain.Backlog.BacklogImport> b)
    {
        b.ToTable("backlog_imports");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.OrgId).IsUnique();
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
    }
}

internal sealed class BlockedSenderConfiguration : IEntityTypeConfiguration<BlockedSender>
{
    public void Configure(EntityTypeBuilder<BlockedSender> b)
    {
        b.ToTable("blocked_senders");
        b.HasKey(x => x.Id);
        b.Property(x => x.Address).HasMaxLength(MailMessage.MaxAddressLength);
        b.Property(x => x.CauseSubject).HasMaxLength(MailMessage.MaxSubjectLength);
        b.Property(x => x.CauseFiles).HasColumnType("text[]");
        b.Property(x => x.CauseCandidateCode).HasMaxLength(20);
        b.HasIndex(x => new { x.OrgId, x.Address }).IsUnique();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
    }
}
