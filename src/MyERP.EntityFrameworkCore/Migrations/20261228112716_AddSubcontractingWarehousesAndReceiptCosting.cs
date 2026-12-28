using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddSubcontractingWarehousesAndReceiptCosting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "RmCostPerQty",
                table: "Pur_SubcontractingReceiptItems",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "SecondaryItemsCostPerQty",
                table: "Pur_SubcontractingReceiptItems",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "ServiceCostPerQty",
                table: "Pur_SubcontractingReceiptItems",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "SubcontractingOrderItemId",
                table: "Pur_SubcontractingOrderSuppliedItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReserveWarehouseId",
                table: "Pur_SubcontractingOrders",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RmCostPerQty",
                table: "Pur_SubcontractingReceiptItems");

            migrationBuilder.DropColumn(
                name: "SecondaryItemsCostPerQty",
                table: "Pur_SubcontractingReceiptItems");

            migrationBuilder.DropColumn(
                name: "ServiceCostPerQty",
                table: "Pur_SubcontractingReceiptItems");

            migrationBuilder.DropColumn(
                name: "SubcontractingOrderItemId",
                table: "Pur_SubcontractingOrderSuppliedItems");

            migrationBuilder.DropColumn(
                name: "ReserveWarehouseId",
                table: "Pur_SubcontractingOrders");
        }
    }
}
