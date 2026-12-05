using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FileLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "file_lifecycle_last_run",
                table: "organizations",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "file_lifecycle_run_on",
                table: "organizations",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "file_lifecycle_last_run",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "file_lifecycle_run_on",
                table: "organizations");
        }
    }
}
