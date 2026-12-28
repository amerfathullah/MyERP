using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class UpdatePromotionalSchemeProductSlabSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Sal_PromotionalSchemeProductDiscountSlabs_Inv_Items_FreeIte~",
                table: "Sal_PromotionalSchemeProductDiscountSlabs");

            migrationBuilder.AlterColumn<Guid>(
                name: "FreeItemId",
                table: "Sal_PromotionalSchemeProductDiscountSlabs",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<bool>(
                name: "IsDisabled",
                table: "Sal_PromotionalSchemeProductDiscountSlabs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddForeignKey(
                name: "FK_Sal_PromotionalSchemeProductDiscountSlabs_Inv_Items_FreeIte~",
                table: "Sal_PromotionalSchemeProductDiscountSlabs",
                column: "FreeItemId",
                principalTable: "Inv_Items",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Sal_PromotionalSchemeProductDiscountSlabs_Inv_Items_FreeIte~",
                table: "Sal_PromotionalSchemeProductDiscountSlabs");

            migrationBuilder.DropColumn(
                name: "IsDisabled",
                table: "Sal_PromotionalSchemeProductDiscountSlabs");

            migrationBuilder.AlterColumn<Guid>(
                name: "FreeItemId",
                table: "Sal_PromotionalSchemeProductDiscountSlabs",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Sal_PromotionalSchemeProductDiscountSlabs_Inv_Items_FreeIte~",
                table: "Sal_PromotionalSchemeProductDiscountSlabs",
                column: "FreeItemId",
                principalTable: "Inv_Items",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
