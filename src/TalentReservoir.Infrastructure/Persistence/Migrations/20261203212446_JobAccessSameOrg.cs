using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class JobAccessSameOrg : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_user_job_access_jobs_job_id",
                table: "user_job_access");

            migrationBuilder.DropForeignKey(
                name: "fk_user_job_access_users_user_id",
                table: "user_job_access");

            migrationBuilder.AddUniqueConstraint(
                name: "ak_users_org_id_id",
                table: "users",
                columns: new[] { "org_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "ak_jobs_org_id_id",
                table: "jobs",
                columns: new[] { "org_id", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_user_job_access_org_id_job_id",
                table: "user_job_access",
                columns: new[] { "org_id", "job_id" });

            migrationBuilder.CreateIndex(
                name: "ix_user_job_access_org_id_user_id",
                table: "user_job_access",
                columns: new[] { "org_id", "user_id" });

            migrationBuilder.AddForeignKey(
                name: "fk_user_job_access_jobs_org_id_job_id",
                table: "user_job_access",
                columns: new[] { "org_id", "job_id" },
                principalTable: "jobs",
                principalColumns: new[] { "org_id", "id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_user_job_access_users_org_id_user_id",
                table: "user_job_access",
                columns: new[] { "org_id", "user_id" },
                principalTable: "users",
                principalColumns: new[] { "org_id", "id" },
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_user_job_access_jobs_org_id_job_id",
                table: "user_job_access");

            migrationBuilder.DropForeignKey(
                name: "fk_user_job_access_users_org_id_user_id",
                table: "user_job_access");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_users_org_id_id",
                table: "users");

            migrationBuilder.DropIndex(
                name: "ix_user_job_access_org_id_job_id",
                table: "user_job_access");

            migrationBuilder.DropIndex(
                name: "ix_user_job_access_org_id_user_id",
                table: "user_job_access");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_jobs_org_id_id",
                table: "jobs");

            migrationBuilder.AddForeignKey(
                name: "fk_user_job_access_jobs_job_id",
                table: "user_job_access",
                column: "job_id",
                principalTable: "jobs",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_user_job_access_users_user_id",
                table: "user_job_access",
                column: "user_id",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
