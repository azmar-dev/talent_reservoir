using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DocumentTypes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "doc_type",
                table: "cv_documents",
                type: "character varying(12)",
                maxLength: 12,
                nullable: false,
                defaultValue: "Cv"); // existing documents were all treated as CVs (ADR 0027)

            migrationBuilder.AddColumn<string>(
                name: "doc_type_by",
                table: "cv_documents",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "doc_type",
                table: "cv_documents");

            migrationBuilder.DropColumn(
                name: "doc_type_by",
                table: "cv_documents");
        }
    }
}
