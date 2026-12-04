using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ThreatPipeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pipeline_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: true),
                    priority = table.Column<short>(type: "smallint", nullable: false),
                    status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    run_after = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    locked_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    locked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_pipeline_jobs", x => x.id);
                    table.ForeignKey(
                        name: "fk_pipeline_jobs_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "stored_files",
                columns: table => new
                {
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    mime_detected = table.Column<string>(type: "character varying(127)", maxLength: 127, nullable: true),
                    original_ext = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    tier = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    object_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    archived_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    compressed_size_bytes = table.Column<long>(type: "bigint", nullable: true),
                    purged_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    av_status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    av_signature = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    av_scanned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("ak_stored_files_org_id_sha256", x => new { x.org_id, x.sha256 });
                    table.CheckConstraint("ck_stored_files_sha256_len", "octet_length(sha256) = 32");
                    table.ForeignKey(
                        name: "fk_stored_files_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "cv_documents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: true),
                    file_sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    sanitized_pdf_sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    text_sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    text_normalized_sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    kind = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    page_count = table.Column<int>(type: "integer", nullable: false),
                    pages_processed = table.Column<int>(type: "integer", nullable: false),
                    language = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    ocr_used = table.Column<bool>(type: "boolean", nullable: false),
                    simhash = table.Column<long>(type: "bigint", nullable: false),
                    text_content = table.Column<string>(type: "text", nullable: false),
                    extract_warnings = table.Column<string[]>(type: "text[]", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cv_documents", x => x.id);
                    table.UniqueConstraint("ak_cv_documents_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_cv_documents_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_cv_documents_stored_files_org_id_file_sha256",
                        columns: x => new { x.org_id, x.file_sha256 },
                        principalTable: "stored_files",
                        principalColumns: new[] { "org_id", "sha256" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_cv_documents_stored_files_org_id_sanitized_pdf_sha256",
                        columns: x => new { x.org_id, x.sanitized_pdf_sha256 },
                        principalTable: "stored_files",
                        principalColumns: new[] { "org_id", "sha256" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "attachments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    message_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_attachment_id = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    file_sha256 = table.Column<byte[]>(type: "bytea", nullable: true),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    declared_mime = table.Column<string>(type: "character varying(127)", maxLength: 127, nullable: true),
                    declared_size = table.Column<long>(type: "bigint", nullable: false),
                    nested = table.Column<bool>(type: "boolean", nullable: false),
                    status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    reject_reason = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    document_id = table.Column<Guid>(type: "uuid", nullable: true),
                    alert_acknowledged_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    alert_acknowledged_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_attachments", x => x.id);
                    table.UniqueConstraint("ak_attachments_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_attachments_cv_documents_org_id_document_id",
                        columns: x => new { x.org_id, x.document_id },
                        principalTable: "cv_documents",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_attachments_mail_messages_org_id_message_id",
                        columns: x => new { x.org_id, x.message_id },
                        principalTable: "mail_messages",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_attachments_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_attachments_stored_files_org_id_file_sha256",
                        columns: x => new { x.org_id, x.file_sha256 },
                        principalTable: "stored_files",
                        principalColumns: new[] { "org_id", "sha256" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_attachments_document_id",
                table: "attachments",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "ix_attachments_message_id_provider_attachment_id",
                table: "attachments",
                columns: new[] { "message_id", "provider_attachment_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_attachments_org_id",
                table: "attachments",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_attachments_org_id_document_id",
                table: "attachments",
                columns: new[] { "org_id", "document_id" });

            migrationBuilder.CreateIndex(
                name: "ix_attachments_org_id_file_sha256",
                table: "attachments",
                columns: new[] { "org_id", "file_sha256" });

            migrationBuilder.CreateIndex(
                name: "ix_attachments_org_id_message_id",
                table: "attachments",
                columns: new[] { "org_id", "message_id" });

            migrationBuilder.CreateIndex(
                name: "ix_attachments_org_id_status_updated_at",
                table: "attachments",
                columns: new[] { "org_id", "status", "updated_at" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_candidate_id",
                table: "cv_documents",
                column: "candidate_id");

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id",
                table: "cv_documents",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_file_sha256",
                table: "cv_documents",
                columns: new[] { "org_id", "file_sha256" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_sanitized_pdf_sha256",
                table: "cv_documents",
                columns: new[] { "org_id", "sanitized_pdf_sha256" });

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_simhash",
                table: "cv_documents",
                columns: new[] { "org_id", "simhash" });

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_text_normalized_sha256",
                table: "cv_documents",
                columns: new[] { "org_id", "text_normalized_sha256" });

            migrationBuilder.CreateIndex(
                name: "ix_pipeline_jobs_kind_locked_at",
                table: "pipeline_jobs",
                columns: new[] { "kind", "locked_at" },
                filter: "status = 'Running'");

            migrationBuilder.CreateIndex(
                name: "ix_pipeline_jobs_kind_priority_run_after",
                table: "pipeline_jobs",
                columns: new[] { "kind", "priority", "run_after" },
                filter: "status = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "ix_pipeline_jobs_org_id",
                table: "pipeline_jobs",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_pipeline_jobs_org_id_status_kind",
                table: "pipeline_jobs",
                columns: new[] { "org_id", "status", "kind" });

            migrationBuilder.CreateIndex(
                name: "ux_pipeline_jobs_live",
                table: "pipeline_jobs",
                columns: new[] { "kind", "entity_id" },
                unique: true,
                filter: "status IN ('Pending', 'Running')");

            migrationBuilder.CreateIndex(
                name: "ix_stored_files_org_id",
                table: "stored_files",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_stored_files_org_id_av_status",
                table: "stored_files",
                columns: new[] { "org_id", "av_status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "attachments");

            migrationBuilder.DropTable(
                name: "pipeline_jobs");

            migrationBuilder.DropTable(
                name: "cv_documents");

            migrationBuilder.DropTable(
                name: "stored_files");
        }
    }
}
