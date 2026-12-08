using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BlockedSenders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "blocked_senders",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    address = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    cause_subject = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    cause_received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cause_files = table.Column<string[]>(type: "text[]", nullable: false),
                    cause_candidate_code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    last_skipped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    blocked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    blocked_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_blocked_senders", x => x.id);
                    table.ForeignKey(
                        name: "fk_blocked_senders_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_blocked_senders_org_id",
                table: "blocked_senders",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_blocked_senders_org_id_address",
                table: "blocked_senders",
                columns: new[] { "org_id", "address" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "blocked_senders");
        }
    }
}
