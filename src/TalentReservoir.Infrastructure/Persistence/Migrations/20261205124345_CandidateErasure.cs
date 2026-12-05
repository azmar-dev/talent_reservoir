using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CandidateErasure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "erased_messages",
                columns: table => new
                {
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<byte[]>(type: "bytea", nullable: false),
                    erasure_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_erased_messages", x => new { x.org_id, x.key });
                    table.ForeignKey(
                        name: "fk_erased_messages_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "erasure_log",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_ids = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    candidate_codes = table.Column<string[]>(type: "text[]", nullable: false),
                    file_sha256s = table.Column<byte[][]>(type: "bytea[]", nullable: false),
                    message_ids = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    message_keys = table.Column<byte[][]>(type: "bytea[]", nullable: false),
                    erased_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    erased_by = table.Column<Guid>(type: "uuid", nullable: true),
                    files_deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_erasure_log", x => x.id);
                    table.ForeignKey(
                        name: "fk_erasure_log_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_erased_messages_org_id",
                table: "erased_messages",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_erasure_log_org_id",
                table: "erasure_log",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_erasure_log_org_id_erased_at",
                table: "erasure_log",
                columns: new[] { "org_id", "erased_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "erased_messages");

            migrationBuilder.DropTable(
                name: "erasure_log");
        }
    }
}
