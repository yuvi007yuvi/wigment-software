using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MRF.Weighment.LocalDatabase.Migrations
{
    /// <inheritdoc />
    public partial class AddSlipPrints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "slip_prints",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    site_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    weighment_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    print_number = table.Column<int>(type: "INTEGER", nullable: false),
                    output = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    printer_name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    printed_by_user_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    printed_at_utc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_slip_prints", x => x.id);
                    table.ForeignKey(
                        name: "fk_slip_prints_weighment_transactions_weighment_id",
                        column: x => x.weighment_id,
                        principalTable: "weighment_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_slip_prints_weighment_id_print_number",
                table: "slip_prints",
                columns: new[] { "weighment_id", "print_number" },
                unique: true);

            // Hand-written: print history is evidence of how many copies exist; append-only.
            // (Safe here: this migration creates the table and rebuilds nothing.)
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_slip_prints_no_update BEFORE UPDATE ON slip_prints " +
                "BEGIN SELECT RAISE(ABORT, 'slip_prints is append-only'); END;");
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_slip_prints_no_delete BEFORE DELETE ON slip_prints " +
                "BEGIN SELECT RAISE(ABORT, 'slip_prints is append-only'); END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_slip_prints_no_delete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_slip_prints_no_update;");
            migrationBuilder.DropTable(
                name: "slip_prints");
        }
    }
}
