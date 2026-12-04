using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CandidatesAndApplications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_cv_documents_candidate_id",
                table: "cv_documents");

            migrationBuilder.DropIndex(
                name: "ix_cv_documents_org_id_simhash",
                table: "cv_documents");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "extracted_at",
                table: "cv_documents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "extraction_json",
                table: "cv_documents",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "extraction_model",
                table: "cv_documents",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "extraction_prompt_version",
                table: "cv_documents",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "extraction_schema_version",
                table: "cv_documents",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "simhash_band0",
                table: "cv_documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "simhash_band1",
                table: "cv_documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "simhash_band2",
                table: "cv_documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "simhash_band3",
                table: "cv_documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "text_normalized_length",
                table: "cv_documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "candidate_code_sequences",
                columns: table => new
                {
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    last_seq = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_code_sequences", x => x.org_id);
                    table.ForeignKey(
                        name: "fk_candidate_code_sequences_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "candidates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    code_seq = table.Column<int>(type: "integer", nullable: false),
                    full_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    primary_email = table.Column<string>(type: "citext", maxLength: 320, nullable: true),
                    primary_phone_e164 = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    location_city = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    location_country = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    headline = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    years_experience = table.Column<decimal>(type: "numeric(4,1)", precision: 4, scale: 1, nullable: true),
                    highest_education_level = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: true),
                    primary_document_id = table.Column<Guid>(type: "uuid", nullable: true),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    times_received = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    notes_md = table.Column<string>(type: "text", nullable: true),
                    tags = table.Column<string[]>(type: "text[]", nullable: false),
                    job_ids = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    merged_into_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidates", x => x.id);
                    table.UniqueConstraint("ak_candidates_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_candidates_candidates_org_id_merged_into_id",
                        columns: x => new { x.org_id, x.merged_into_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_candidates_cv_documents_org_id_primary_document_id",
                        columns: x => new { x.org_id, x.primary_document_id },
                        principalTable: "cv_documents",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_candidates_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "cv_document_files",
                columns: table => new
                {
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    file_sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    linked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cv_document_files", x => new { x.org_id, x.file_sha256 });
                    table.ForeignKey(
                        name: "fk_cv_document_files_cv_documents_org_id_document_id",
                        columns: x => new { x.org_id, x.document_id },
                        principalTable: "cv_documents",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_cv_document_files_stored_files_org_id_file_sha256",
                        columns: x => new { x.org_id, x.file_sha256 },
                        principalTable: "stored_files",
                        principalColumns: new[] { "org_id", "sha256" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "search_outbox",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entity = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    op = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_search_outbox", x => x.id);
                    table.ForeignKey(
                        name: "fk_search_outbox_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "applications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    message_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    attribution = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    attribution_confidence = table.Column<float>(type: "real", nullable: true),
                    stage = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_applications", x => x.id);
                    table.UniqueConstraint("ak_applications_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_applications_candidates_org_id_candidate_id",
                        columns: x => new { x.org_id, x.candidate_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_applications_cv_documents_org_id_document_id",
                        columns: x => new { x.org_id, x.document_id },
                        principalTable: "cv_documents",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_applications_jobs_org_id_job_id",
                        columns: x => new { x.org_id, x.job_id },
                        principalTable: "jobs",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_applications_mail_messages_org_id_message_id",
                        columns: x => new { x.org_id, x.message_id },
                        principalTable: "mail_messages",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "candidate_conflicts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_a_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_b_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    resolved_by = table.Column<Guid>(type: "uuid", nullable: true),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_conflicts", x => x.id);
                    table.ForeignKey(
                        name: "fk_candidate_conflicts_candidates_org_id_candidate_a_id",
                        columns: x => new { x.org_id, x.candidate_a_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_candidate_conflicts_candidates_org_id_candidate_b_id",
                        columns: x => new { x.org_id, x.candidate_b_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_candidate_conflicts_cv_documents_org_id_document_id",
                        columns: x => new { x.org_id, x.document_id },
                        principalTable: "cv_documents",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "candidate_identifiers",
                columns: table => new
                {
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    value_normalized = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_document_id = table.Column<Guid>(type: "uuid", nullable: true),
                    shared = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_identifiers", x => new { x.org_id, x.kind, x.value_normalized });
                    table.ForeignKey(
                        name: "fk_candidate_identifiers_candidates_org_id_candidate_id",
                        columns: x => new { x.org_id, x.candidate_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_candidate_identifiers_cv_documents_org_id_source_document_id",
                        columns: x => new { x.org_id, x.source_document_id },
                        principalTable: "cv_documents",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "application_messages",
                columns: table => new
                {
                    application_id = table.Column<Guid>(type: "uuid", nullable: false),
                    message_id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    from_candidate = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_application_messages", x => new { x.application_id, x.message_id });
                    table.ForeignKey(
                        name: "fk_application_messages_applications_org_id_application_id",
                        columns: x => new { x.org_id, x.application_id },
                        principalTable: "applications",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_application_messages_mail_messages_org_id_message_id",
                        columns: x => new { x.org_id, x.message_id },
                        principalTable: "mail_messages",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_candidate_id",
                table: "cv_documents",
                columns: new[] { "org_id", "candidate_id" });

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_simhash_band0",
                table: "cv_documents",
                columns: new[] { "org_id", "simhash_band0" },
                filter: "text_normalized_length >= 300");

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_simhash_band1",
                table: "cv_documents",
                columns: new[] { "org_id", "simhash_band1" },
                filter: "text_normalized_length >= 300");

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_simhash_band2",
                table: "cv_documents",
                columns: new[] { "org_id", "simhash_band2" },
                filter: "text_normalized_length >= 300");

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_simhash_band3",
                table: "cv_documents",
                columns: new[] { "org_id", "simhash_band3" },
                filter: "text_normalized_length >= 300");

            migrationBuilder.CreateIndex(
                name: "ix_application_messages_org_id",
                table: "application_messages",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_application_messages_org_id_application_id",
                table: "application_messages",
                columns: new[] { "org_id", "application_id" });

            migrationBuilder.CreateIndex(
                name: "ix_application_messages_org_id_message_id",
                table: "application_messages",
                columns: new[] { "org_id", "message_id" });

            migrationBuilder.CreateIndex(
                name: "ix_applications_org_id",
                table: "applications",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_applications_org_id_candidate_id_received_at",
                table: "applications",
                columns: new[] { "org_id", "candidate_id", "received_at" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_applications_org_id_document_id",
                table: "applications",
                columns: new[] { "org_id", "document_id" });

            migrationBuilder.CreateIndex(
                name: "ix_applications_org_id_job_id_received_at",
                table: "applications",
                columns: new[] { "org_id", "job_id", "received_at" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_applications_org_id_message_id",
                table: "applications",
                columns: new[] { "org_id", "message_id" });

            migrationBuilder.CreateIndex(
                name: "ux_applications_candidate_job_document",
                table: "applications",
                columns: new[] { "org_id", "candidate_id", "job_id", "document_id" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_candidate_conflicts_org_id",
                table: "candidate_conflicts",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_conflicts_org_id_candidate_a_id",
                table: "candidate_conflicts",
                columns: new[] { "org_id", "candidate_a_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_conflicts_org_id_candidate_b_id",
                table: "candidate_conflicts",
                columns: new[] { "org_id", "candidate_b_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_conflicts_org_id_document_id_candidate_a_id_candi",
                table: "candidate_conflicts",
                columns: new[] { "org_id", "document_id", "candidate_a_id", "candidate_b_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_candidate_conflicts_org_id_status_created_at",
                table: "candidate_conflicts",
                columns: new[] { "org_id", "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_identifiers_candidate_id",
                table: "candidate_identifiers",
                column: "candidate_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_identifiers_org_id",
                table: "candidate_identifiers",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_identifiers_org_id_candidate_id",
                table: "candidate_identifiers",
                columns: new[] { "org_id", "candidate_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_identifiers_org_id_source_document_id",
                table: "candidate_identifiers",
                columns: new[] { "org_id", "source_document_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidates_full_name",
                table: "candidates",
                column: "full_name")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_candidates_org_id",
                table: "candidates",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidates_org_id_code",
                table: "candidates",
                columns: new[] { "org_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_candidates_org_id_last_seen_at",
                table: "candidates",
                columns: new[] { "org_id", "last_seen_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_candidates_org_id_merged_into_id",
                table: "candidates",
                columns: new[] { "org_id", "merged_into_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidates_org_id_primary_document_id",
                table: "candidates",
                columns: new[] { "org_id", "primary_document_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidates_org_id_primary_email",
                table: "candidates",
                columns: new[] { "org_id", "primary_email" });

            migrationBuilder.CreateIndex(
                name: "ix_candidates_org_id_primary_phone_e164",
                table: "candidates",
                columns: new[] { "org_id", "primary_phone_e164" });

            migrationBuilder.CreateIndex(
                name: "ix_cv_document_files_document_id",
                table: "cv_document_files",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "ix_cv_document_files_org_id",
                table: "cv_document_files",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_cv_document_files_org_id_document_id",
                table: "cv_document_files",
                columns: new[] { "org_id", "document_id" });

            migrationBuilder.CreateIndex(
                name: "ix_search_outbox_org_id",
                table: "search_outbox",
                column: "org_id");

            migrationBuilder.AddForeignKey(
                name: "fk_cv_documents_candidates_org_id_candidate_id",
                table: "cv_documents",
                columns: new[] { "org_id", "candidate_id" },
                principalTable: "candidates",
                principalColumns: new[] { "org_id", "id" },
                onDelete: ReferentialAction.Restrict);

            // Phase 4 documents: SimHash bands. Their normalized text was not stored, so its length is unknown: 0 keeps them
            // out of text matching (ADR 0011 §2); identity matching still links them.
            migrationBuilder.Sql("""
                UPDATE cv_documents SET
                    simhash_band0 = (simhash & 65535)::int,
                    simhash_band1 = ((simhash >> 16) & 65535)::int,
                    simhash_band2 = ((simhash >> 32) & 65535)::int,
                    simhash_band3 = ((simhash >> 48) & 65535)::int,
                    text_normalized_length = 0;
                """);
            // Attachments extracted before this phase get their resolution queued, and their documents the AI extraction.
            migrationBuilder.Sql("""
                INSERT INTO pipeline_jobs (id, org_id, kind, entity_id, priority, status, attempts, run_after, created_at)
                SELECT gen_random_uuid(), org_id, 'attachment.resolve', id, 1, 'Pending', 0, now(), now()
                FROM attachments WHERE status = 'Extracted' AND document_id IS NOT NULL
                ON CONFLICT DO NOTHING;
                INSERT INTO pipeline_jobs (id, org_id, kind, entity_id, priority, status, attempts, run_after, created_at)
                SELECT gen_random_uuid(), org_id, 'document.llm_extract', id, 1, 'Pending', 0, now(), now()
                FROM cv_documents WHERE extracted_at IS NULL
                ON CONFLICT DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_cv_documents_candidates_org_id_candidate_id",
                table: "cv_documents");

            migrationBuilder.DropTable(
                name: "application_messages");

            migrationBuilder.DropTable(
                name: "candidate_code_sequences");

            migrationBuilder.DropTable(
                name: "candidate_conflicts");

            migrationBuilder.DropTable(
                name: "candidate_identifiers");

            migrationBuilder.DropTable(
                name: "cv_document_files");

            migrationBuilder.DropTable(
                name: "search_outbox");

            migrationBuilder.DropTable(
                name: "applications");

            migrationBuilder.DropTable(
                name: "candidates");

            migrationBuilder.DropIndex(
                name: "ix_cv_documents_org_id_candidate_id",
                table: "cv_documents");

            migrationBuilder.DropIndex(
                name: "ix_cv_documents_org_id_simhash_band0",
                table: "cv_documents");

            migrationBuilder.DropIndex(
                name: "ix_cv_documents_org_id_simhash_band1",
                table: "cv_documents");

            migrationBuilder.DropIndex(
                name: "ix_cv_documents_org_id_simhash_band2",
                table: "cv_documents");

            migrationBuilder.DropIndex(
                name: "ix_cv_documents_org_id_simhash_band3",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "extracted_at",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "extraction_json",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "extraction_model",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "extraction_prompt_version",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "extraction_schema_version",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "simhash_band0",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "simhash_band1",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "simhash_band2",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "simhash_band3",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "text_normalized_length",
                table: "cv_documents");

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_candidate_id",
                table: "cv_documents",
                column: "candidate_id");

            migrationBuilder.CreateIndex(
                name: "ix_cv_documents_org_id_simhash",
                table: "cv_documents",
                columns: new[] { "org_id", "simhash" });
        }
    }
}
