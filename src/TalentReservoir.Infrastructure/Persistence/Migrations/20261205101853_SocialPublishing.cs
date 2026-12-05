using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SocialPublishing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "job_posts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    channel = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    kind = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    language = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    status = table.Column<string>(type: "character varying(14)", maxLength: 14, nullable: false),
                    content = table.Column<string>(type: "character varying(6000)", maxLength: 6000, nullable: false),
                    text_status = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    image_status = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    image_key = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    text_model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    text_prompt_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    scheduled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    send_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    external_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    external_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    published_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_job_posts", x => x.id);
                    table.ForeignKey(
                        name: "fk_job_posts_jobs_org_id_job_id",
                        columns: x => new { x.org_id, x.job_id },
                        principalTable: "jobs",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_job_posts_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "social_accounts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    channel = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    app_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    app_secret_encrypted = table.Column<byte[]>(type: "bytea", nullable: true),
                    external_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    page_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    token_encrypted = table.Column<byte[]>(type: "bytea", nullable: true),
                    refresh_token_encrypted = table.Column<byte[]>(type: "bytea", nullable: true),
                    token_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    refresh_token_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    capability = table.Column<string>(type: "character varying(14)", maxLength: 14, nullable: false),
                    connect_state = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    state_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                    state_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    state_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    pending_encrypted = table.Column<byte[]>(type: "bytea", nullable: true),
                    page_choices_json = table.Column<string>(type: "jsonb", nullable: true),
                    last_check_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_social_accounts", x => x.id);
                    table.ForeignKey(
                        name: "fk_social_accounts_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_job_posts_job_id_created_at",
                table: "job_posts",
                columns: new[] { "job_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_job_posts_org_id",
                table: "job_posts",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_job_posts_org_id_job_id",
                table: "job_posts",
                columns: new[] { "org_id", "job_id" });

            migrationBuilder.CreateIndex(
                name: "ix_job_posts_scheduled_at",
                table: "job_posts",
                column: "scheduled_at",
                filter: "status = 'Scheduled'");

            migrationBuilder.CreateIndex(
                name: "ix_social_accounts_org_id",
                table: "social_accounts",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_social_accounts_org_id_channel",
                table: "social_accounts",
                columns: new[] { "org_id", "channel" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "job_posts");

            migrationBuilder.DropTable(
                name: "social_accounts");
        }
    }
}
