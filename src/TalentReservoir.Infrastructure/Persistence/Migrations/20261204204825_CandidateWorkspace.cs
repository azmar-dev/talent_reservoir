using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CandidateWorkspace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "manual_fields",
                table: "candidates",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "suggested_at",
                table: "applications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "suggested_by",
                table: "applications",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "suggested_stage",
                table: "applications",
                type: "character varying(12)",
                maxLength: 12,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "candidate_notes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    author_id = table.Column<Guid>(type: "uuid", nullable: false),
                    body = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_notes", x => x.id);
                    table.ForeignKey(
                        name: "fk_candidate_notes_candidates_org_id_candidate_id",
                        columns: x => new { x.org_id, x.candidate_id },
                        principalTable: "candidates",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_candidate_notes_users_org_id_author_id",
                        columns: x => new { x.org_id, x.author_id },
                        principalTable: "users",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_notes_org_id",
                table: "candidate_notes",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_notes_org_id_author_id",
                table: "candidate_notes",
                columns: new[] { "org_id", "author_id" });

            migrationBuilder.CreateIndex(
                name: "ix_candidate_notes_org_id_candidate_id_created_at",
                table: "candidate_notes",
                columns: new[] { "org_id", "candidate_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "candidate_notes");

            migrationBuilder.DropColumn(
                name: "manual_fields",
                table: "candidates");

            migrationBuilder.DropColumn(
                name: "suggested_at",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "suggested_by",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "suggested_stage",
                table: "applications");
        }
    }
}
