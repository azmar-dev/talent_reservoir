using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GmailSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "client_id",
                table: "mail_sources",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64,
                oldNullable: true);

            migrationBuilder.AddColumn<string>(
                name: "auth_method",
                table: "mail_sources",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "AppCredentials"); // existing sources are all Microsoft 365

            migrationBuilder.AddColumn<byte[]>(
                name: "auth_pending_encrypted",
                table: "mail_sources",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "auth_state_expires_at",
                table: "mail_sources",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "auth_state_hash",
                table: "mail_sources",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "auth_state_user_id",
                table: "mail_sources",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "auth_method",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "auth_pending_encrypted",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "auth_state_expires_at",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "auth_state_hash",
                table: "mail_sources");

            migrationBuilder.DropColumn(
                name: "auth_state_user_id",
                table: "mail_sources");

            migrationBuilder.AlterColumn<string>(
                name: "client_id",
                table: "mail_sources",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(255)",
                oldMaxLength: 255,
                oldNullable: true);
        }
    }
}
