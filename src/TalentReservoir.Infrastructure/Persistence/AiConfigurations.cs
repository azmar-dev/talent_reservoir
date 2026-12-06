using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Organizations;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class LlmProviderConfigConfiguration : IEntityTypeConfiguration<LlmProviderConfig>
{
    public void Configure(EntityTypeBuilder<LlmProviderConfig> b)
    {
        b.ToTable("llm_providers");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasAlternateKey(x => new { x.OrgId, x.Id });
        b.Property(x => x.Key).IsRequired().HasMaxLength(LlmProviderConfig.MaxKeyLength);
        b.HasIndex(x => new { x.OrgId, x.Key }).IsUnique();
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.BaseUrl).IsRequired().HasMaxLength(LlmProviderConfig.MaxUrlLength);
        b.Property(x => x.Model).IsRequired().HasMaxLength(LlmProviderConfig.MaxModelLength);
        b.Property(x => x.DataPolicy).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.CostInPer1M).HasPrecision(12, 6);
        b.Property(x => x.CostOutPer1M).HasPrecision(12, 6);
        b.Property(x => x.TestStatus).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.TestMessage).HasMaxLength(LlmProviderConfig.MaxMessageLength);
        b.Property(x => x.ExtraRequestJson).HasMaxLength(ExtraRequestSettings.MaxLength);
    }
}

internal sealed class LlmRouteConfiguration : IEntityTypeConfiguration<LlmRoute>
{
    public void Configure(EntityTypeBuilder<LlmRoute> b)
    {
        b.ToTable("llm_routes");
        b.HasKey(x => new { x.OrgId, x.Purpose });
        b.Property(x => x.Purpose).HasMaxLength(20);
        b.HasOne<LlmProviderConfig>().WithMany().HasForeignKey(x => new { x.OrgId, x.ProviderId }).HasPrincipalKey(p => new { p.OrgId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<LlmProviderConfig>().WithMany().HasForeignKey(x => new { x.OrgId, x.FallbackProviderId }).HasPrincipalKey(p => new { p.OrgId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class LlmUsageConfiguration : IEntityTypeConfiguration<LlmUsage>
{
    public void Configure(EntityTypeBuilder<LlmUsage> b)
    {
        b.ToTable("llm_usage");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).UseIdentityAlwaysColumn();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.ProviderKey).IsRequired().HasMaxLength(40);
        b.Property(x => x.Model).IsRequired().HasMaxLength(100);
        b.Property(x => x.Purpose).IsRequired().HasMaxLength(20);
        b.Property(x => x.CostUsd).HasPrecision(10, 5);
        b.Property(x => x.PromptHash).HasMaxLength(12);
        b.Property(x => x.SchemaHash).HasMaxLength(12);
        b.HasIndex(x => new { x.OrgId, x.At });
    }
}

internal sealed class LlmBatchConfiguration : IEntityTypeConfiguration<LlmBatch>
{
    public void Configure(EntityTypeBuilder<LlmBatch> b)
    {
        b.ToTable("llm_batches");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasAlternateKey(x => new { x.OrgId, x.Id });
        b.HasOne<LlmProviderConfig>().WithMany().HasForeignKey(x => new { x.OrgId, x.ProviderId }).HasPrincipalKey(p => new { p.OrgId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Handle).IsRequired().HasMaxLength(LlmBatch.MaxHandleLength);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.Error).HasMaxLength(LlmBatchItem.MaxErrorLength);
        b.HasIndex(x => x.Status).HasFilter("status = 'Submitted'");
    }
}

internal sealed class LlmBatchItemConfiguration : IEntityTypeConfiguration<LlmBatchItem>
{
    public void Configure(EntityTypeBuilder<LlmBatchItem> b)
    {
        b.ToTable("llm_batch_items");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<LlmProviderConfig>().WithMany().HasForeignKey(x => new { x.OrgId, x.ProviderId }).HasPrincipalKey(p => new { p.OrgId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<LlmBatch>().WithMany().HasForeignKey(x => new { x.OrgId, x.BatchId }).HasPrincipalKey(p => new { p.OrgId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Kind).IsRequired().HasMaxLength(40);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.RequestJson).IsRequired().HasColumnName("request").HasColumnType("jsonb");
        b.Property(x => x.AnswerJson).HasColumnName("answer").HasColumnType("jsonb");
        b.Property(x => x.PromptHash).IsRequired().HasMaxLength(12);
        b.Property(x => x.Model).HasMaxLength(100);
        b.Property(x => x.Error).HasMaxLength(LlmBatchItem.MaxErrorLength);
        // One open item per stage and entity: queuing again is a no-op (rule 10).
        b.HasIndex(x => new { x.Kind, x.EntityId }).IsUnique().HasFilter("status IN ('Queued', 'Submitted')").HasDatabaseName("ux_llm_batch_items_open");
        b.HasIndex(x => new { x.OrgId, x.ProviderId, x.Status });
    }
}
