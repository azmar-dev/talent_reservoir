using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BacklogImport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "subject_key",
                table: "mail_messages",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "use_batch_for_backlog",
                table: "llm_providers",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "attribution_model",
                table: "applications",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "attribution_prompt_version",
                table: "applications",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "attribution_reason",
                table: "applications",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "suggested_job_id",
                table: "applications",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "backlog_imports",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    started_by = table.Column<Guid>(type: "uuid", nullable: true),
                    resumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    processed_at_resume = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_backlog_imports", x => x.id);
                    table.ForeignKey(
                        name: "fk_backlog_imports_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "llm_batches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_id = table.Column<Guid>(type: "uuid", nullable: false),
                    handle = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    item_count = table.Column<int>(type: "integer", nullable: false),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    polled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    error = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_llm_batches", x => x.id);
                    table.UniqueConstraint("ak_llm_batches_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_llm_batches_llm_providers_org_id_provider_id",
                        columns: x => new { x.org_id, x.provider_id },
                        principalTable: "llm_providers",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "llm_batch_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_id = table.Column<Guid>(type: "uuid", nullable: false),
                    batch_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    request = table.Column<string>(type: "jsonb", nullable: false),
                    prompt_hash = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    answer = table.Column<string>(type: "jsonb", nullable: true),
                    model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    error = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_llm_batch_items", x => x.id);
                    table.ForeignKey(
                        name: "fk_llm_batch_items_llm_batches_org_id_batch_id",
                        columns: x => new { x.org_id, x.batch_id },
                        principalTable: "llm_batches",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_llm_batch_items_llm_providers_org_id_provider_id",
                        columns: x => new { x.org_id, x.provider_id },
                        principalTable: "llm_providers",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_org_id_subject_key",
                table: "mail_messages",
                columns: new[] { "org_id", "subject_key" },
                filter: "is_backlog");

            migrationBuilder.CreateIndex(
                name: "ix_applications_org_id_suggested_job_id",
                table: "applications",
                columns: new[] { "org_id", "suggested_job_id" });

            migrationBuilder.CreateIndex(
                name: "ix_backlog_imports_org_id",
                table: "backlog_imports",
                column: "org_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_llm_batch_items_org_id",
                table: "llm_batch_items",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_llm_batch_items_org_id_batch_id",
                table: "llm_batch_items",
                columns: new[] { "org_id", "batch_id" });

            migrationBuilder.CreateIndex(
                name: "ix_llm_batch_items_org_id_provider_id_status",
                table: "llm_batch_items",
                columns: new[] { "org_id", "provider_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ux_llm_batch_items_open",
                table: "llm_batch_items",
                columns: new[] { "kind", "entity_id" },
                unique: true,
                filter: "status IN ('Queued', 'Submitted')");

            migrationBuilder.CreateIndex(
                name: "ix_llm_batches_org_id",
                table: "llm_batches",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_llm_batches_org_id_provider_id",
                table: "llm_batches",
                columns: new[] { "org_id", "provider_id" });

            migrationBuilder.CreateIndex(
                name: "ix_llm_batches_status",
                table: "llm_batches",
                column: "status",
                filter: "status = 'Submitted'");

            migrationBuilder.AddForeignKey(
                name: "fk_applications_jobs_org_id_suggested_job_id",
                table: "applications",
                columns: new[] { "org_id", "suggested_job_id" },
                principalTable: "jobs",
                principalColumns: new[] { "org_id", "id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_applications_jobs_org_id_suggested_job_id",
                table: "applications");

            migrationBuilder.DropTable(
                name: "backlog_imports");

            migrationBuilder.DropTable(
                name: "llm_batch_items");

            migrationBuilder.DropTable(
                name: "llm_batches");

            migrationBuilder.DropIndex(
                name: "ix_mail_messages_org_id_subject_key",
                table: "mail_messages");

            migrationBuilder.DropIndex(
                name: "ix_applications_org_id_suggested_job_id",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "subject_key",
                table: "mail_messages");

            migrationBuilder.DropColumn(
                name: "use_batch_for_backlog",
                table: "llm_providers");

            migrationBuilder.DropColumn(
                name: "attribution_model",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "attribution_prompt_version",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "attribution_reason",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "suggested_job_id",
                table: "applications");
        }
    }
}
