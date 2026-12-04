using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AiExtractionAndScoring : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "extraction_error",
                table: "cv_documents",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "extraction_status",
                table: "cv_documents",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "Pending");

            migrationBuilder.AddColumn<short>(
                name: "general_quality_score",
                table: "cv_documents",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "general_quality_score",
                table: "candidates",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "fit_breakdown",
                table: "applications",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "fit_rating",
                table: "applications",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "fit_score",
                table: "applications",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "knockout_failed",
                table: "applications",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "scored_at",
                table: "applications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "scored_model",
                table: "applications",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "scored_prompt_version",
                table: "applications",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "scored_with_rubric_version",
                table: "applications",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "candidate_certifications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    issuer = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    year = table.Column<int>(type: "integer", nullable: true),
                    source = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_certifications", x => x.id);
                    table.ForeignKey(
                        name: "fk_candidate_certifications_candidates_org_id_candidate_id",
                        columns: x => new { x.org_id, x.candidate_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "candidate_education",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    level = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    degree = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    field = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    institution = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    graduation_year = table.Column<int>(type: "integer", nullable: true),
                    source = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_education", x => x.id);
                    table.ForeignKey(
                        name: "fk_candidate_education_candidates_org_id_candidate_id",
                        columns: x => new { x.org_id, x.candidate_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "candidate_experience",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ordinal = table.Column<int>(type: "integer", nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    title_normalized = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    company = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    industry = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    seniority = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    start_date = table.Column<string>(type: "character varying(7)", maxLength: 7, nullable: true),
                    end_date = table.Column<string>(type: "character varying(7)", maxLength: 7, nullable: true),
                    is_current = table.Column<bool>(type: "boolean", nullable: false),
                    summary = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: true),
                    source = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_experience", x => x.id);
                    table.ForeignKey(
                        name: "fk_candidate_experience_candidates_org_id_candidate_id",
                        columns: x => new { x.org_id, x.candidate_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "candidate_languages",
                columns: table => new
                {
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    language = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    proficiency = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    source = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_languages", x => new { x.candidate_id, x.language });
                    table.ForeignKey(
                        name: "fk_candidate_languages_candidates_org_id_candidate_id",
                        columns: x => new { x.org_id, x.candidate_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "llm_providers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    base_url = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    api_key_encrypted = table.Column<byte[]>(type: "bytea", nullable: true),
                    data_policy = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    rpm = table.Column<int>(type: "integer", nullable: false),
                    tpm = table.Column<int>(type: "integer", nullable: false),
                    cost_in_per1m = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                    cost_out_per1m = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    supports_pattern = table.Column<bool>(type: "boolean", nullable: false),
                    supports_length_limits = table.Column<bool>(type: "boolean", nullable: false),
                    test_status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    test_message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    tested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_llm_providers", x => x.id);
                    table.UniqueConstraint("ak_llm_providers_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_llm_providers_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "llm_usage",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_id = table.Column<Guid>(type: "uuid", nullable: true),
                    provider_key = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    purpose = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    input_tokens = table.Column<int>(type: "integer", nullable: false),
                    output_tokens = table.Column<int>(type: "integer", nullable: false),
                    cost_usd = table.Column<decimal>(type: "numeric(10,5)", precision: 10, scale: 5, nullable: false),
                    repair = table.Column<bool>(type: "boolean", nullable: false),
                    valid = table.Column<bool>(type: "boolean", nullable: false),
                    backlog = table.Column<bool>(type: "boolean", nullable: false),
                    prompt_hash = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: true),
                    schema_hash = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: true),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_llm_usage", x => x.id);
                    table.ForeignKey(
                        name: "fk_llm_usage_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "skills",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "citext", maxLength: 100, nullable: false),
                    canonical_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_skills", x => x.id);
                    table.UniqueConstraint("ak_skills_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_skills_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_skills_skills_org_id_canonical_id",
                        columns: x => new { x.org_id, x.canonical_id },
                        principalTable: "skills",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "llm_routes",
                columns: table => new
                {
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    purpose = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    provider_id = table.Column<Guid>(type: "uuid", nullable: false),
                    fallback_provider_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_llm_routes", x => new { x.org_id, x.purpose });
                    table.ForeignKey(
                        name: "fk_llm_routes_llm_providers_org_id_fallback_provider_id",
                        columns: x => new { x.org_id, x.fallback_provider_id },
                        principalTable: "llm_providers",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_llm_routes_llm_providers_org_id_provider_id",
                        columns: x => new { x.org_id, x.provider_id },
                        principalTable: "llm_providers",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "candidate_skills",
                columns: table => new
                {
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    skill_id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    years = table.Column<decimal>(type: "numeric(4,1)", precision: 4, scale: 1, nullable: true),
                    level = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    source = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_skills", x => new { x.candidate_id, x.skill_id });
                    table.ForeignKey(
                        name: "fk_candidate_skills_candidates_org_id_candidate_id",
                        columns: x => new { x.org_id, x.candidate_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_candidate_skills_skills_org_id_skill_id",
                        columns: x => new { x.org_id, x.skill_id },
                        principalTable: "skills",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_applications_org_id_job_id_fit_score",
                table: "applications",
                columns: new[] { "org_id", "job_id", "fit_score" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_certifications_org_id",
                table: "candidate_certifications",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_certifications_org_id_candidate_id",
                table: "candidate_certifications",
                columns: new[] { "org_id", "candidate_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_education_org_id",
                table: "candidate_education",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_education_org_id_candidate_id",
                table: "candidate_education",
                columns: new[] { "org_id", "candidate_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_experience_org_id",
                table: "candidate_experience",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_experience_org_id_candidate_id",
                table: "candidate_experience",
                columns: new[] { "org_id", "candidate_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_experience_org_id_title_normalized",
                table: "candidate_experience",
                columns: new[] { "org_id", "title_normalized" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_languages_org_id",
                table: "candidate_languages",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_languages_org_id_candidate_id",
                table: "candidate_languages",
                columns: new[] { "org_id", "candidate_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_skills_org_id",
                table: "candidate_skills",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_skills_org_id_candidate_id",
                table: "candidate_skills",
                columns: new[] { "org_id", "candidate_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_skills_org_id_skill_id",
                table: "candidate_skills",
                columns: new[] { "org_id", "skill_id" });

            migrationBuilder.CreateIndex(
                name: "ix_llm_providers_org_id",
                table: "llm_providers",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_llm_providers_org_id_key",
                table: "llm_providers",
                columns: new[] { "org_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_llm_routes_org_id",
                table: "llm_routes",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_llm_routes_org_id_fallback_provider_id",
                table: "llm_routes",
                columns: new[] { "org_id", "fallback_provider_id" });

            migrationBuilder.CreateIndex(
                name: "ix_llm_routes_org_id_provider_id",
                table: "llm_routes",
                columns: new[] { "org_id", "provider_id" });

            migrationBuilder.CreateIndex(
                name: "ix_llm_usage_org_id",
                table: "llm_usage",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_llm_usage_org_id_at",
                table: "llm_usage",
                columns: new[] { "org_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_skills_name",
                table: "skills",
                column: "name")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_skills_org_id",
                table: "skills",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_skills_org_id_canonical_id",
                table: "skills",
                columns: new[] { "org_id", "canonical_id" });

            migrationBuilder.CreateIndex(
                name: "ix_skills_org_id_name",
                table: "skills",
                columns: new[] { "org_id", "name" },
                unique: true);

            // Before Phase 6 no provider existed, so no document was extracted; any stored answer was never validated
            // (review L6 of Phase 5): every document goes through the validated extraction once.
            migrationBuilder.Sql("""
                UPDATE cv_documents SET extraction_json = NULL, extraction_model = NULL, extraction_prompt_version = NULL,
                    extraction_schema_version = NULL, extracted_at = NULL, extraction_status = 'Pending'
                WHERE extraction_json IS NOT NULL;
                INSERT INTO pipeline_jobs (id, org_id, kind, entity_id, priority, status, attempts, run_after, created_at)
                SELECT gen_random_uuid(), org_id, 'document.llm_extract', id, 1, 'Pending', 0, now(), now()
                FROM cv_documents WHERE extraction_status = 'Pending'
                ON CONFLICT DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "candidate_certifications");

            migrationBuilder.DropTable(
                name: "candidate_education");

            migrationBuilder.DropTable(
                name: "candidate_experience");

            migrationBuilder.DropTable(
                name: "candidate_languages");

            migrationBuilder.DropTable(
                name: "candidate_skills");

            migrationBuilder.DropTable(
                name: "llm_routes");

            migrationBuilder.DropTable(
                name: "llm_usage");

            migrationBuilder.DropTable(
                name: "skills");

            migrationBuilder.DropTable(
                name: "llm_providers");

            migrationBuilder.DropIndex(
                name: "ix_applications_org_id_job_id_fit_score",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "extraction_error",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "extraction_status",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "general_quality_score",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "general_quality_score",
                table: "candidates");

            migrationBuilder.DropColumn(
                name: "fit_breakdown",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "fit_rating",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "fit_score",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "knockout_failed",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "scored_at",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "scored_model",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "scored_prompt_version",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "scored_with_rubric_version",
                table: "applications");
        }
    }
}
