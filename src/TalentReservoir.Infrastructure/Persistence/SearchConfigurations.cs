using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Search;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class SavedSearchConfiguration : IEntityTypeConfiguration<SavedSearch>
{
    public void Configure(EntityTypeBuilder<SavedSearch> b)
    {
        b.ToTable("saved_searches");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Name).HasMaxLength(SavedSearch.MaxNameLength).HasColumnType("citext");
        b.Property(x => x.QueryJson).HasColumnName("query").HasColumnType("jsonb");
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => new { x.OrgId, x.UserId }).HasPrincipalKey(u => new { u.OrgId, u.Id }).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.OrgId, x.UserId, x.Name }).IsUnique();
        b.HasIndex(x => new { x.OrgId, x.UserId }).HasFilter("alert_enabled").HasDatabaseName("ix_saved_searches_alerts");
        // Two digest passes at once (overlapping Workers): the second save fails, so no email goes out twice (review C-M1).
        b.Property(x => x.AlertSentOn).IsConcurrencyToken();
    }
}
