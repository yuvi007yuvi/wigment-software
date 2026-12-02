using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MRF.Weighment.LocalDatabase.Migrations
{
    /// <inheritdoc />
    public partial class AddVehicleDefaultMaterial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "default_material_id",
                table: "vehicles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_vehicles_default_material_id",
                table: "vehicles",
                column: "default_material_id");

            migrationBuilder.AddForeignKey(
                name: "fk_vehicles_materials_default_material_id",
                table: "vehicles",
                column: "default_material_id",
                principalTable: "materials",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_vehicles_materials_default_material_id",
                table: "vehicles");

            migrationBuilder.DropIndex(
                name: "ix_vehicles_default_material_id",
                table: "vehicles");

            migrationBuilder.DropColumn(
                name: "default_material_id",
                table: "vehicles");
        }
    }
}
