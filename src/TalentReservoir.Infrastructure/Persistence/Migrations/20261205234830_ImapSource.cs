using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ImapSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "imap_certificate_pin",
                table: "mail_sources",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "imap_host",
                table: "mail_sources",
                type: "character varying(253)",
                maxLength: 253,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "imap_port",
                table: "mail_sources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "imap_security",
                table: "mail_sources",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "imap_seen_certificate",
                table: "mail_sources",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "imap_username",
                table: "mail_sources",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_mail_sources_imap",
                table: "mail_sources",
                sql: "kind <> 'Imap' OR (imap_host IS NOT NULL AND imap_port IS NOT NULL AND imap_security IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_mail_sources_imap_port",
                table: "mail_sources",
                sql: "imap_port IS NULL OR imap_port BETWEEN 1 AND 65535");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_mail_sources_imap",
                table: "mail_sources");

            migrationBuilder.DropCheckConstraint(
                name: "ck_mail_sources_imap_port",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "imap_certificate_pin",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "imap_host",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "imap_port",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "imap_security",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "imap_seen_certificate",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "imap_username",
                table: "mail_sources");
        }
    }
}
