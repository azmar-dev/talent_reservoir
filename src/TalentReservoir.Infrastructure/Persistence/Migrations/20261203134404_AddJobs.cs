using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "job_code_sequences",
                columns: table => new
                {
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    year = table.Column<int>(type: "integer", nullable: false),
                    last_seq = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_job_code_sequences", x => new { x.org_id, x.year });
                    table.ForeignKey(
                        name: "fk_job_code_sequences_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    code_prefix = table.Column<string>(type: "character varying(6)", maxLength: 6, nullable: false),
                    code_year = table.Column<int>(type: "integer", nullable: false),
                    code_seq = table.Column<int>(type: "integer", nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    department = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    location = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    employment_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    seniority = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    description_md = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: true),
                    requirements_md = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: true),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    opens_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closes_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    is_legacy = table.Column<bool>(type: "boolean", nullable: false),
                    legacy_aliases = table.Column<List<string>>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    rubric = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{\"version\":1,\"criteria\":[],\"knockout\":[]}'::jsonb"),
                    rubric_version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_jobs", x => x.id);
                    table.CheckConstraint("ck_jobs_code_seq", "code_seq BETWEEN 1 AND 999999 AND code_year BETWEEN 2000 AND 2099");
                    table.CheckConstraint("ck_jobs_dates", "closes_at IS NULL OR opens_at IS NULL OR closes_at >= opens_at");
                    table.CheckConstraint("ck_jobs_legacy_status", "is_legacy = (status = 'Legacy' OR (status = 'Archived' AND is_legacy))");
                    table.ForeignKey(
                        name: "fk_jobs_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_job_access",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    granted_by = table.Column<Guid>(type: "uuid", nullable: true),
                    granted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_job_access", x => new { x.user_id, x.job_id });
                    table.ForeignKey(
                        name: "fk_user_job_access_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_user_job_access_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_job_code_sequences_org_id",
                table: "job_code_sequences",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_org_id",
                table: "jobs",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_org_id_code",
                table: "jobs",
                columns: new[] { "org_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_jobs_org_id_code_year_code_seq",
                table: "jobs",
                columns: new[] { "org_id", "code_year", "code_seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_jobs_org_id_status",
                table: "jobs",
                columns: new[] { "org_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_jobs_title",
                table: "jobs",
                column: "title")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_user_job_access_job_id",
                table: "user_job_access",
                column: "job_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_job_access_org_id",
                table: "user_job_access",
                column: "org_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "job_code_sequences");

            migrationBuilder.DropTable(
                name: "user_job_access");

            migrationBuilder.DropTable(
                name: "jobs");
        }
    }
}
