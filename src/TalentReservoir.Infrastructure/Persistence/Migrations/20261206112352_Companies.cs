using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Companies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_media_assets_org_id_purpose",
                table: "media_assets");

            migrationBuilder.DropIndex(
                name: "ix_jobs_org_id_code_year_code_seq",
                table: "jobs");

            migrationBuilder.DropPrimaryKey(
                name: "pk_job_code_sequences",
                table: "job_code_sequences");

            migrationBuilder.AddColumn<Guid>(
                name: "company_id",
                table: "media_assets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "company_id",
                table: "jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "prefix",
                table: "job_code_sequences",
                type: "character varying(6)",
                maxLength: 6,
                nullable: false,
                defaultValue: "");

            // Until now one counter per org and year served every prefix; it continues as the group prefix's counter
            // (ADR 0026). Its value is at least every number issued, so no Job ID is ever issued twice.
            migrationBuilder.Sql("""
                UPDATE job_code_sequences s
                SET prefix = COALESCE(o.settings ->> 'job_code_prefix', 'JOB')
                FROM organizations o
                WHERE o.id = s.org_id;
                """);

            migrationBuilder.AddPrimaryKey(
                name: "pk_job_code_sequences",
                table: "job_code_sequences",
                columns: new[] { "org_id", "prefix", "year" });

            migrationBuilder.CreateTable(
                name: "companies",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    job_code_prefix = table.Column<string>(type: "character varying(6)", maxLength: 6, nullable: false),
                    settings = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    archived = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_companies", x => x.id);
                    table.UniqueConstraint("ak_companies_org_id_id", x => new { x.org_id, x.id });
                    table.CheckConstraint("ck_companies_prefix", "job_code_prefix ~ '^[A-Z]{2,6}$'");
                    table.ForeignKey(
                        name: "fk_companies_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_media_assets_org_id_company_id_purpose",
                table: "media_assets",
                columns: new[] { "org_id", "company_id", "purpose" },
                unique: true,
                filter: "active")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_jobs_org_id_code_prefix_code_year_code_seq",
                table: "jobs",
                columns: new[] { "org_id", "code_prefix", "code_year", "code_seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_jobs_org_id_code_year_code_seq",
                table: "jobs",
                columns: new[] { "org_id", "code_year", "code_seq" });

            migrationBuilder.CreateIndex(
                name: "ix_jobs_org_id_company_id",
                table: "jobs",
                columns: new[] { "org_id", "company_id" });

            migrationBuilder.CreateIndex(
                name: "ix_companies_org_id",
                table: "companies",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_companies_org_id_job_code_prefix",
                table: "companies",
                columns: new[] { "org_id", "job_code_prefix" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_companies_org_id_name",
                table: "companies",
                columns: new[] { "org_id", "name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_jobs_companies_org_id_company_id",
                table: "jobs",
                columns: new[] { "org_id", "company_id" },
                principalTable: "companies",
                principalColumns: new[] { "org_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_media_assets_companies_org_id_company_id",
                table: "media_assets",
                columns: new[] { "org_id", "company_id" },
                principalTable: "companies",
                principalColumns: new[] { "org_id", "id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_jobs_companies_org_id_company_id",
                table: "jobs");

            migrationBuilder.DropForeignKey(
                name: "fk_media_assets_companies_org_id_company_id",
                table: "media_assets");

            migrationBuilder.DropTable(
                name: "companies");

            migrationBuilder.DropIndex(
                name: "ix_media_assets_org_id_company_id_purpose",
                table: "media_assets");

            migrationBuilder.DropIndex(
                name: "ix_jobs_org_id_code_prefix_code_year_code_seq",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "ix_jobs_org_id_code_year_code_seq",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "ix_jobs_org_id_company_id",
                table: "jobs");

            // Back to one counter per org and year: keep the highest; company logos go (the old index allows one per org).
            // Jobs of different prefixes that share a year and number block the old unique index: Down then fails.
            migrationBuilder.Sql("""
                DELETE FROM job_code_sequences s USING job_code_sequences t
                WHERE s.org_id = t.org_id AND s.year = t.year AND (s.last_seq, s.prefix) < (t.last_seq, t.prefix);
                DELETE FROM media_assets WHERE company_id IS NOT NULL;
                """);

            migrationBuilder.DropPrimaryKey(
                name: "pk_job_code_sequences",
                table: "job_code_sequences");

            migrationBuilder.DropColumn(
                name: "company_id",
                table: "media_assets");

            migrationBuilder.DropColumn(
                name: "company_id",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "prefix",
                table: "job_code_sequences");

            migrationBuilder.AddPrimaryKey(
                name: "pk_job_code_sequences",
                table: "job_code_sequences",
                columns: new[] { "org_id", "year" });

            migrationBuilder.CreateIndex(
                name: "ix_media_assets_org_id_purpose",
                table: "media_assets",
                columns: new[] { "org_id", "purpose" },
                unique: true,
                filter: "active");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_org_id_code_year_code_seq",
                table: "jobs",
                columns: new[] { "org_id", "code_year", "code_seq" },
                unique: true);
        }
    }
}
