using System.Reflection;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Common;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Domain.Operations;
using TalentReservoir.Domain.Organizations;

namespace TalentReservoir.Infrastructure.Persistence;

/// <summary>
/// Main EF Core context. Every <see cref="IOrgScoped"/> entity gets the named query filter
/// <see cref="TenantFilter"/> bound to the scoped <see cref="ITenantContext"/>; with no tenant set,
/// any query on such an entity throws <see cref="TenantNotSetException"/> (ADR 0002).
/// </summary>
public class AppDbContext : IdentityDbContext<AppUser, AppRole, Guid>
{
    public const string TenantFilter = "Tenant";

    private static readonly MethodInfo ApplyTenantFilterMethod =
        typeof(AppDbContext).GetMethod(nameof(ApplyTenantFilter), BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly ITenantContext _tenant;
    private readonly IClock _clock;

    public AppDbContext(DbContextOptions<AppDbContext> options, ITenantContext tenant, IClock clock)
        : this((DbContextOptions)options, tenant, clock)
    {
    }

    protected AppDbContext(DbContextOptions options, ITenantContext tenant, IClock clock) : base(options)
    {
        _tenant = tenant;
        _clock = clock;
    }

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<ServiceHealthEntry> ServiceHealth => Set<ServiceHealthEntry>();
    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<JobCodeSequence> JobCodeSequences => Set<JobCodeSequence>();
    public DbSet<Company> Companies => Set<Company>();
    public DbSet<UserJobAccess> UserJobAccess => Set<UserJobAccess>();
    public DbSet<MailSource> MailSources => Set<MailSource>();
    public DbSet<MailMessage> MailMessages => Set<MailMessage>();
    public DbSet<BlockedSender> BlockedSenders => Set<BlockedSender>();
    public DbSet<StoredFile> StoredFiles => Set<StoredFile>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<CvDocument> CvDocuments => Set<CvDocument>();
    public DbSet<PipelineJob> PipelineJobs => Set<PipelineJob>();
    public DbSet<CvDocumentFile> CvDocumentFiles => Set<CvDocumentFile>();
    public DbSet<Candidate> Candidates => Set<Candidate>();
    public DbSet<CandidateIdentifier> CandidateIdentifiers => Set<CandidateIdentifier>();
    public DbSet<CandidateConflict> CandidateConflicts => Set<CandidateConflict>();
    public DbSet<CandidateCodeSequence> CandidateCodeSequences => Set<CandidateCodeSequence>();
    public DbSet<JobApplication> Applications => Set<JobApplication>();
    public DbSet<ApplicationMessage> ApplicationMessages => Set<ApplicationMessage>();
    public DbSet<SearchOutboxEntry> SearchOutbox => Set<SearchOutboxEntry>();
    public DbSet<LlmProviderConfig> LlmProviders => Set<LlmProviderConfig>();
    public DbSet<LlmRoute> LlmRoutes => Set<LlmRoute>();
    public DbSet<LlmUsage> LlmUsage => Set<LlmUsage>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<CandidateSkill> CandidateSkills => Set<CandidateSkill>();
    public DbSet<CandidateExperience> CandidateExperience => Set<CandidateExperience>();
    public DbSet<CandidateEducation> CandidateEducation => Set<CandidateEducation>();
    public DbSet<CandidateLanguage> CandidateLanguages => Set<CandidateLanguage>();
    public DbSet<CandidateCertification> CandidateCertifications => Set<CandidateCertification>();
    public DbSet<Domain.Search.SavedSearch> SavedSearches => Set<Domain.Search.SavedSearch>();
    public DbSet<CandidateNote> CandidateNotes => Set<CandidateNote>();
    public DbSet<Domain.Backlog.BacklogImport> BacklogImports => Set<Domain.Backlog.BacklogImport>();
    public DbSet<LlmBatch> LlmBatches => Set<LlmBatch>();
    public DbSet<LlmBatchItem> LlmBatchItems => Set<LlmBatchItem>();
    public DbSet<Domain.Social.SocialAccount> SocialAccounts => Set<Domain.Social.SocialAccount>();
    public DbSet<Domain.Social.JobPost> JobPosts => Set<Domain.Social.JobPost>();
    public DbSet<Domain.Jobs.JobTextDraft> JobTextDrafts => Set<Domain.Jobs.JobTextDraft>();
    public DbSet<Domain.Social.CardPreview> CardPreviews => Set<Domain.Social.CardPreview>();
    public DbSet<ErasureEntry> ErasureLog => Set<ErasureEntry>();
    public DbSet<ErasedMessage> ErasedMessages => Set<ErasedMessage>();

    // Identity/security/system tables: not tenant-filtered; accessed only through SessionService,
    // AuditLog, invite/email services and UserDirectory (ADR 0006).
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<AuditEntry> AuditLog => Set<AuditEntry>();
    public DbSet<UserInvite> UserInvites => Set<UserInvite>();
    public DbSet<SystemEmail> SystemEmails => Set<SystemEmail>();
    public DbSet<EmailSettings> EmailSettings => Set<EmailSettings>();

    /// <summary>Evaluated by EF on every query that touches an org-scoped entity. Throws when no tenant is set.</summary>
    internal Guid CurrentOrgId => _tenant.OrgId;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.HasPostgresExtension("citext");
        builder.HasPostgresExtension("pg_trgm");
        builder.HasPostgresExtension("pgcrypto");

        base.OnModelCreating(builder); // Identity model first; our configurations rename and extend it.

        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        // Passkeys (ADR 0021), mapped as Identity schema v3 maps them: the base model does not add them here.
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserPasskey<Guid>>(b =>
        {
            b.ToTable("user_passkeys");
            b.HasKey(p => p.CredentialId);
            b.Property(p => p.CredentialId).HasMaxLength(1024);
            b.HasOne<AppUser>().WithMany().HasForeignKey(p => p.UserId).IsRequired().OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(p => p.UserId);
            b.OwnsOne(p => p.Data).ToJson();
        });

        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            if (typeof(IOrgScoped).IsAssignableFrom(entityType.ClrType) && entityType.BaseType is null)
                ApplyTenantFilterMethod.MakeGenericMethod(entityType.ClrType).Invoke(this, [builder]);
        }
    }

    private void ApplyTenantFilter<TEntity>(ModelBuilder modelBuilder) where TEntity : class, IOrgScoped
    {
        modelBuilder.Entity<TEntity>().HasQueryFilter(TenantFilter, e => e.OrgId == CurrentOrgId);
        modelBuilder.Entity<TEntity>().HasIndex(e => e.OrgId);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ApplyRules();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ApplyRules();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void ApplyRules()
    {
        var now = _clock.UtcNow;
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.Entity is IOrgScoped scoped && entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                var orgId = _tenant.OrgId; // throws when no tenant: writes fail closed too
                if (entry.State == EntityState.Added && scoped.OrgId == Guid.Empty)
                    scoped.OrgId = orgId;
                if (scoped.OrgId != orgId)
                    throw new InvalidOperationException(
                        $"Refusing to write {entry.Metadata.ClrType.Name}: it belongs to another org than the current tenant.");
                if (entry.State == EntityState.Modified && entry.Property(nameof(IOrgScoped.OrgId)).IsModified)
                    throw new InvalidOperationException($"OrgId of {entry.Metadata.ClrType.Name} cannot be changed.");
            }

            if (entry.Entity is IAuditedEntity audited)
            {
                if (entry.State == EntityState.Added && audited.CreatedAt == default)
                    audited.CreatedAt = now;
                else if (entry.State == EntityState.Modified)
                    audited.UpdatedAt = now;
            }
        }
    }
}
