using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerStatementSchedule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastStatementDate",
                table: "Sal_Customers",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StatementFrequency",
                table: "Sal_Customers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StatementStartDate",
                table: "Sal_Customers",
                type: "timestamp without time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastStatementDate",
                table: "Sal_Customers");

            migrationBuilder.DropColumn(
                name: "StatementFrequency",
                table: "Sal_Customers");

            migrationBuilder.DropColumn(
                name: "StatementStartDate",
                table: "Sal_Customers");
        }
    }
}
