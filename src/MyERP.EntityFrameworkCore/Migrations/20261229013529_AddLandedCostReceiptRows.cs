using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddLandedCostReceiptRows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ReceiptItemId",
                table: "Inv_LandedCostItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WarehouseId",
                table: "Inv_LandedCostItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CurrencyCode",
                table: "Inv_LandedCostCharges",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ExchangeRate",
                table: "Inv_LandedCostCharges",
                type: "numeric(18,8)",
                nullable: false,
                defaultValue: 1m);

            migrationBuilder.CreateIndex(
                name: "IX_Inv_LandedCostItems_ReceiptId",
                table: "Inv_LandedCostItems",
                column: "ReceiptId");

            migrationBuilder.CreateIndex(
                name: "IX_Inv_LandedCostItems_WarehouseId",
                table: "Inv_LandedCostItems",
                column: "WarehouseId");

            migrationBuilder.AddForeignKey(
                name: "FK_Inv_LandedCostItems_Inv_Warehouses_WarehouseId",
                table: "Inv_LandedCostItems",
                column: "WarehouseId",
                principalTable: "Inv_Warehouses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Inv_LandedCostItems_Inv_Warehouses_WarehouseId",
                table: "Inv_LandedCostItems");

            migrationBuilder.DropIndex(
                name: "IX_Inv_LandedCostItems_ReceiptId",
                table: "Inv_LandedCostItems");

            migrationBuilder.DropIndex(
                name: "IX_Inv_LandedCostItems_WarehouseId",
                table: "Inv_LandedCostItems");

            migrationBuilder.DropColumn(
                name: "ReceiptItemId",
                table: "Inv_LandedCostItems");

            migrationBuilder.DropColumn(
                name: "WarehouseId",
                table: "Inv_LandedCostItems");

            migrationBuilder.DropColumn(
                name: "CurrencyCode",
                table: "Inv_LandedCostCharges");

            migrationBuilder.DropColumn(
                name: "ExchangeRate",
                table: "Inv_LandedCostCharges");
        }
    }
}
