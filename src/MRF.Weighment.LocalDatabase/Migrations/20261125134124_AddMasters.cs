using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MRF.Weighment.LocalDatabase.Migrations
{
    /// <inheritdoc />
    public partial class AddMasters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "materials",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    category = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    code = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    site_ids = table.Column<string>(type: "TEXT", nullable: false),
                    is_active = table.Column<bool>(type: "INTEGER", nullable: false),
                    created_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_materials", x => x.id);
                    table.ForeignKey(
                        name: "fk_materials_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "parties",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    roles = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    phone = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                    address = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    tax_id = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    code = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    site_ids = table.Column<string>(type: "TEXT", nullable: false),
                    is_active = table.Column<bool>(type: "INTEGER", nullable: false),
                    created_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_parties", x => x.id);
                    table.ForeignKey(
                        name: "fk_parties_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_weighment_transactions_material_id",
                table: "weighment_transactions",
                column: "material_id");

            migrationBuilder.CreateIndex(
                name: "ix_weighment_transactions_party_id",
                table: "weighment_transactions",
                column: "party_id");

            migrationBuilder.CreateIndex(
                name: "ix_materials_client_id_code",
                table: "materials",
                columns: new[] { "client_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_parties_client_id_code",
                table: "parties",
                columns: new[] { "client_id", "code" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_weighment_transactions_materials_material_id",
                table: "weighment_transactions",
                column: "material_id",
                principalTable: "materials",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_weighment_transactions_parties_party_id",
                table: "weighment_transactions",
                column: "party_id",
                principalTable: "parties",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // NOTE: on SQLite the foreign keys above rebuild weighment_transactions at the END of
            // this migration, which drops its triggers. They are restored by the next migration
            // (RestoreWeighmentTriggers) because SQL placed here would run before the rebuild.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_weighment_transactions_materials_material_id",
                table: "weighment_transactions");

            migrationBuilder.DropForeignKey(
                name: "fk_weighment_transactions_parties_party_id",
                table: "weighment_transactions");

            migrationBuilder.DropTable(
                name: "materials");

            migrationBuilder.DropTable(
                name: "parties");

            migrationBuilder.DropIndex(
                name: "ix_weighment_transactions_material_id",
                table: "weighment_transactions");

            migrationBuilder.DropIndex(
                name: "ix_weighment_transactions_party_id",
                table: "weighment_transactions");
        }
    }
}
