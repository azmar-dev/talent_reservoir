using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentReservoir.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMailSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "mail_sources",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    kind = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    address = table.Column<string>(type: "citext", maxLength: 320, nullable: false),
                    folder = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false, defaultValue: "Inbox"),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true),
                    client_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    config_encrypted = table.Column<byte[]>(type: "bytea", nullable: false),
                    config_version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    credential_summary = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    sync_state = table.Column<string>(type: "jsonb", nullable: true),
                    mode = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    backfill_before = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_sync_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sync_lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_sync_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_success_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false),
                    test_status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    test_message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    test_requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    test_completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    test_lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mail_sources", x => x.id);
                    table.UniqueConstraint("ak_mail_sources_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_mail_sources_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "mail_messages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    org_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_message_id = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    internet_message_id = table.Column<string>(type: "character varying(998)", maxLength: 998, nullable: true),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    from_address = table.Column<string>(type: "citext", maxLength: 320, nullable: true),
                    from_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    subject = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    body_text_snippet = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    job_match = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    is_backlog = table.Column<bool>(type: "boolean", nullable: false),
                    attachment_count = table.Column<int>(type: "integer", nullable: false),
                    duplicate_of_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mail_messages", x => x.id);
                    table.UniqueConstraint("ak_mail_messages_org_id_id", x => new { x.org_id, x.id });
                    table.ForeignKey(
                        name: "fk_mail_messages_jobs_org_id_job_id",
                        columns: x => new { x.org_id, x.job_id },
                        principalTable: "jobs",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_mail_messages_mail_messages_org_id_duplicate_of_id",
                        columns: x => new { x.org_id, x.duplicate_of_id },
                        principalTable: "mail_messages",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_mail_messages_mail_sources_org_id_source_id",
                        columns: x => new { x.org_id, x.source_id },
                        principalTable: "mail_sources",
                        principalColumns: new[] { "org_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_mail_messages_organizations_org_id",
                        column: x => x.org_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_job_id",
                table: "mail_messages",
                column: "job_id");

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_org_id",
                table: "mail_messages",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_org_id_duplicate_of_id",
                table: "mail_messages",
                columns: new[] { "org_id", "duplicate_of_id" });

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_org_id_internet_message_id",
                table: "mail_messages",
                columns: new[] { "org_id", "internet_message_id" });

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_org_id_job_id",
                table: "mail_messages",
                columns: new[] { "org_id", "job_id" });

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_org_id_received_at",
                table: "mail_messages",
                columns: new[] { "org_id", "received_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_org_id_source_id",
                table: "mail_messages",
                columns: new[] { "org_id", "source_id" });

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_source_id_provider_message_id",
                table: "mail_messages",
                columns: new[] { "source_id", "provider_message_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_mail_messages_source_id_received_at",
                table: "mail_messages",
                columns: new[] { "source_id", "received_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_mail_sources_next_sync_at",
                table: "mail_sources",
                column: "next_sync_at",
                filter: "enabled");

            migrationBuilder.CreateIndex(
                name: "ix_mail_sources_org_id",
                table: "mail_sources",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "ix_mail_sources_org_id_name",
                table: "mail_sources",
                columns: new[] { "org_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_mail_sources_test_requested_at",
                table: "mail_sources",
                column: "test_requested_at",
                filter: "test_status = 'Pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "mail_messages");

            migrationBuilder.DropTable(
                name: "mail_sources");
        }
    }
}
