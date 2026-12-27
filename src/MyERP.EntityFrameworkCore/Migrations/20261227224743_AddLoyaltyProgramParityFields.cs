using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddLoyaltyProgramParityFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoOptIn",
                table: "Sal_LoyaltyPrograms",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "CustomerGroupId",
                table: "Sal_LoyaltyPrograms",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CustomerTerritoryId",
                table: "Sal_LoyaltyPrograms",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FromDate",
                table: "Sal_LoyaltyPrograms",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ToDate",
                table: "Sal_LoyaltyPrograms",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PurchaseAmount",
                table: "Sal_LoyaltyPointEntries",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "LoyaltyProgramTier",
                table: "Sal_Customers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoOptIn",
                table: "Sal_LoyaltyPrograms");

            migrationBuilder.DropColumn(
                name: "CustomerGroupId",
                table: "Sal_LoyaltyPrograms");

            migrationBuilder.DropColumn(
                name: "CustomerTerritoryId",
                table: "Sal_LoyaltyPrograms");

            migrationBuilder.DropColumn(
                name: "FromDate",
                table: "Sal_LoyaltyPrograms");

            migrationBuilder.DropColumn(
                name: "ToDate",
                table: "Sal_LoyaltyPrograms");

            migrationBuilder.DropColumn(
                name: "PurchaseAmount",
                table: "Sal_LoyaltyPointEntries");

            migrationBuilder.DropColumn(
                name: "LoyaltyProgramTier",
                table: "Sal_Customers");
        }
    }
}
