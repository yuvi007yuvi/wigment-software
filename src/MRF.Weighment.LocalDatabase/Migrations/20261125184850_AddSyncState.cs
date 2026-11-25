using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MRF.Weighment.LocalDatabase.Migrations
{
    /// <inheritdoc />
    public partial class AddSyncState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "sync_conflicts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    entity_type = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    entity_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false),
                    detail = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    detected_at_utc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_conflicts", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "sync_deliveries",
                columns: table => new
                {
                    outbox_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    last_error = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    next_attempt_at_utc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_deliveries", x => x.outbox_id);
                    table.ForeignKey(
                        name: "fk_sync_deliveries_sync_outbox_outbox_id",
                        column: x => x.outbox_id,
                        principalTable: "sync_outbox",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sync_status",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false),
                    last_success_utc = table.Column<long>(type: "INTEGER", nullable: true),
                    last_attempt_utc = table.Column<long>(type: "INTEGER", nullable: true),
                    last_error = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    audit_watermark_utc = table.Column<long>(type: "INTEGER", nullable: true),
                    audit_watermark_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    configuration_revision_pulled = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_status", x => x.id);
                    table.CheckConstraint("ck_sync_status_singleton", "id = 1");
                });

            migrationBuilder.CreateIndex(
                name: "ix_sync_deliveries_next_attempt_at_utc",
                table: "sync_deliveries",
                column: "next_attempt_at_utc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sync_conflicts");

            migrationBuilder.DropTable(
                name: "sync_deliveries");

            migrationBuilder.DropTable(
                name: "sync_status");
        }
    }
}
