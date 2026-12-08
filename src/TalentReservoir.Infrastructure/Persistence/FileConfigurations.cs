using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;

namespace TalentReservoir.Infrastructure.Persistence;

internal sealed class StoredFileConfiguration : IEntityTypeConfiguration<StoredFile>
{
    public void Configure(EntityTypeBuilder<StoredFile> b)
    {
        b.ToTable("stored_files", t => t.HasCheckConstraint("ck_stored_files_sha256_len", "octet_length(sha256) = 32"));
        b.HasKey(x => new { x.OrgId, x.Sha256 });
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.MimeDetected).HasMaxLength(127);
        b.Property(x => x.OriginalExt).HasMaxLength(10);
        b.Property(x => x.Tier).HasConversion<string>().HasMaxLength(10);
        b.Property(x => x.ObjectKey).HasMaxLength(200);
        b.Property(x => x.AvStatus).HasConversion<string>().HasMaxLength(10);
        b.Property(x => x.AvSignature).HasMaxLength(StoredFile.MaxSignatureLength);
        b.HasIndex(x => new { x.OrgId, x.AvStatus });
    }
}

internal sealed class AttachmentConfiguration : IEntityTypeConfiguration<Attachment>
{
    public void Configure(EntityTypeBuilder<Attachment> b)
    {
        b.ToTable("attachments");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasAlternateKey(x => new { x.OrgId, x.Id });
        // Same-org composite keys: an attachment can only point at its own org's message, file and document.
        b.HasOne<MailMessage>().WithMany().HasForeignKey(x => new { x.OrgId, x.MessageId }).HasPrincipalKey(m => new { m.OrgId, m.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StoredFile>().WithMany().HasForeignKey(x => new { x.OrgId, x.FileSha256 }).HasPrincipalKey(f => new { f.OrgId, f.Sha256 })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<CvDocument>().WithMany().HasForeignKey(x => new { x.OrgId, x.DocumentId }).HasPrincipalKey(d => new { d.OrgId, d.Id })
            .OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.ProviderAttachmentId).IsRequired().HasMaxLength(Attachment.MaxProviderIdLength);
        b.HasIndex(x => new { x.MessageId, x.ProviderAttachmentId }).IsUnique(); // re-listing is a no-op (rule 10)
        b.Property(x => x.FileName).HasMaxLength(Attachment.MaxFileNameLength);
        b.Property(x => x.DeclaredMime).HasMaxLength(Attachment.MaxMimeLength);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.RejectReason).HasMaxLength(20);
        b.Property(x => x.Error).HasMaxLength(Attachment.MaxErrorLength);
        b.HasIndex(x => new { x.OrgId, x.Status, x.UpdatedAt }).IsDescending(false, false, true);
        b.HasIndex(x => new { x.OrgId, x.FileSha256 });
        b.HasIndex(x => x.DocumentId);
    }
}

internal sealed class CvDocumentConfiguration : IEntityTypeConfiguration<CvDocument>
{
    public void Configure(EntityTypeBuilder<CvDocument> b)
    {
        b.ToTable("cv_documents");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.HasAlternateKey(x => new { x.OrgId, x.Id });
        b.HasOne<StoredFile>().WithMany().HasForeignKey(x => new { x.OrgId, x.FileSha256 }).HasPrincipalKey(f => new { f.OrgId, f.Sha256 })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StoredFile>().WithMany().HasForeignKey(x => new { x.OrgId, x.SanitizedPdfSha256 }).HasPrincipalKey(f => new { f.OrgId, f.Sha256 })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.OrgId, x.FileSha256 }).IsUnique(); // doc 03 §5.1: one document per file
        b.HasIndex(x => new { x.OrgId, x.TextNormalizedSha256 });
        // Near-duplicate lookup: one index per band, only over texts long enough to compare (ADR 0011).
        const string comparable = "text_normalized_length >= 300";
        b.HasIndex(x => new { x.OrgId, x.SimhashBand0 }).HasFilter(comparable);
        b.HasIndex(x => new { x.OrgId, x.SimhashBand1 }).HasFilter(comparable);
        b.HasIndex(x => new { x.OrgId, x.SimhashBand2 }).HasFilter(comparable);
        b.HasIndex(x => new { x.OrgId, x.SimhashBand3 }).HasFilter(comparable);
        b.HasIndex(x => new { x.OrgId, x.CandidateId });
        b.HasOne<TalentReservoir.Domain.Candidates.Candidate>().WithMany().HasForeignKey(x => new { x.OrgId, x.CandidateId })
            .HasPrincipalKey(c => new { c.OrgId, c.Id }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.ExtractionJson).HasColumnType("jsonb");
        b.Property(x => x.ExtractionModel).HasMaxLength(100);
        b.Property(x => x.ExtractionPromptVersion).HasMaxLength(40);
        b.Property(x => x.ExtractionSchemaVersion).HasMaxLength(40);
        b.Property(x => x.ExtractionStatus).HasConversion<string>().HasMaxLength(8);
        b.Property(x => x.DocType).HasConversion<string>().HasMaxLength(12);
        b.Property(x => x.DocTypeBy).HasMaxLength(CvDocument.MaxDocTypeByLength);
        b.Property(x => x.ExtractionError).HasMaxLength(500);
        b.Property(x => x.Kind).IsRequired().HasMaxLength(CvDocument.MaxKindLength);
        b.Property(x => x.Language).HasMaxLength(CvDocument.MaxLanguageLength);
        b.Property(x => x.TextContent).IsRequired();
        // Deep text search (doc 05 §5): a stored tsvector of the text's first 100,000 characters (english), and trigrams
        // for literal substrings.
        b.Property<NpgsqlTypes.NpgsqlTsVector>(Search.TextSearch.SearchVectorProperty).HasColumnName(Search.TextSearch.SearchVectorColumn)
            .HasComputedColumnSql($"to_tsvector('english'::regconfig, left(text_content, {Search.TextSearch.MaxTextChars}))", stored: true);
        b.HasIndex(Search.TextSearch.SearchVectorProperty).HasMethod("gin").HasDatabaseName("ix_cv_documents_search_vector");
        b.HasIndex(x => x.TextContent).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_cv_documents_text_trgm");
    }
}

internal sealed class PipelineJobConfiguration : IEntityTypeConfiguration<PipelineJob>
{
    public void Configure(EntityTypeBuilder<PipelineJob> b)
    {
        b.ToTable("pipeline_jobs");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrgId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Kind).IsRequired().HasMaxLength(40);
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(10);
        b.Property(x => x.LockedBy).HasMaxLength(PipelineJob.MaxLockedByLength);
        b.Property(x => x.LastError).HasMaxLength(PipelineJob.MaxErrorLength);
        // Idempotency: one live job per (kind, entity); a finished one can be queued again (retry, re-run).
        b.HasIndex(x => new { x.Kind, x.EntityId }).IsUnique().HasFilter("status IN ('Pending', 'Running')")
            .HasDatabaseName("ux_pipeline_jobs_live");
        // The claim query: due pending jobs per kind, live before backlog.
        b.HasIndex(x => new { x.Kind, x.Priority, x.RunAfter }).HasFilter("status = 'Pending'");
        b.HasIndex(x => new { x.Kind, x.LockedAt }).HasFilter("status = 'Running'");
        b.HasIndex(x => new { x.OrgId, x.Status, x.Kind });
    }
}
