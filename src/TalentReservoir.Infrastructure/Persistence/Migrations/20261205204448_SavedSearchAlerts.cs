using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SavedSearchAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "alert_enabled",
                table: "saved_searches",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateOnly>(
                name: "alert_sent_on",
                table: "saved_searches",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "alert_since",
                table: "saved_searches",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "seen_at",
                table: "saved_searches",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_saved_searches_alerts",
                table: "saved_searches",
                columns: new[] { "org_id", "user_id" },
                filter: "alert_enabled");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_saved_searches_alerts",
                table: "saved_searches");

            migrationBuilder.DropColumn(
                name: "alert_enabled",
                table: "saved_searches");

            migrationBuilder.DropColumn(
                name: "alert_sent_on",
                table: "saved_searches");

            migrationBuilder.DropColumn(
                name: "alert_since",
                table: "saved_searches");

            migrationBuilder.DropColumn(
                name: "seen_at",
                table: "saved_searches");
        }
    }
}
