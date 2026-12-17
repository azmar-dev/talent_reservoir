using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SystemEmailSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "email_settings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    transport = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    from_address = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    graph_tenant_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    graph_client_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    smtp_host = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true),
                    smtp_port = table.Column<int>(type: "integer", nullable: true),
                    smtp_security = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    smtp_username = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    secret_encrypted = table.Column<byte[]>(type: "bytea", nullable: true),
                    secret_updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true),
                    test_status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    test_requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    test_requested_by = table.Column<Guid>(type: "uuid", nullable: true),
                    test_completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    test_message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    test_lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_email_settings", x => x.id);
                    table.ForeignKey(
                        name: "fk_email_settings_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_email_settings_org_id",
                table: "email_settings",
                column: "org_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_email_settings_test_requested_at",
                table: "email_settings",
                column: "test_requested_at",
                filter: "test_status = 'Pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "email_settings");
        }
    }
}
