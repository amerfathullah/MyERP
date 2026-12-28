using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddTimesheetBilling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "TotalHours",
                table: "Prj_Timesheets",
                type: "numeric(18,6)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "TotalBillableHours",
                table: "Prj_Timesheets",
                type: "numeric(18,6)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.AddColumn<string>(
                name: "Currency",
                table: "Prj_Timesheets",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CustomerId",
                table: "Prj_Timesheets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ExchangeRate",
                table: "Prj_Timesheets",
                type: "numeric(18,9)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "PerBilled",
                table: "Prj_Timesheets",
                type: "numeric(5,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "TotalBilledAmount",
                table: "Prj_Timesheets",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "TotalBilledHours",
                table: "Prj_Timesheets",
                type: "numeric(18,6)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AlterColumn<decimal>(
                name: "Hours",
                table: "Prj_TimesheetDetails",
                type: "numeric(18,6)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.AddColumn<decimal>(
                name: "BillingHours",
                table: "Prj_TimesheetDetails",
                type: "numeric(18,6)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "IsCompleted",
                table: "Prj_TimesheetDetails",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "Sal_SalesInvoiceTimesheets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SalesInvoiceId = table.Column<Guid>(type: "uuid", nullable: false),
                    TimesheetId = table.Column<Guid>(type: "uuid", nullable: false),
                    TimesheetDetailId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActivityType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    BillingHours = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    BillingAmount = table.Column<decimal>(type: "numeric(18,2)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Sal_SalesInvoiceTimesheets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Sal_SalesInvoiceTimesheets_Prj_Timesheets_TimesheetId",
                        column: x => x.TimesheetId,
                        principalTable: "Prj_Timesheets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Sal_SalesInvoiceTimesheets_Sal_SalesInvoices_SalesInvoiceId",
                        column: x => x.SalesInvoiceId,
                        principalTable: "Sal_SalesInvoices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Prj_Timesheets_CustomerId",
                table: "Prj_Timesheets",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_Prj_TimesheetDetails_SalesInvoiceId",
                table: "Prj_TimesheetDetails",
                column: "SalesInvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_Sal_SalesInvoiceTimesheets_SalesInvoiceId_TimesheetDetailId",
                table: "Sal_SalesInvoiceTimesheets",
                columns: new[] { "SalesInvoiceId", "TimesheetDetailId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Sal_SalesInvoiceTimesheets_TimesheetDetailId",
                table: "Sal_SalesInvoiceTimesheets",
                column: "TimesheetDetailId");

            migrationBuilder.CreateIndex(
                name: "IX_Sal_SalesInvoiceTimesheets_TimesheetId",
                table: "Sal_SalesInvoiceTimesheets",
                column: "TimesheetId");

            migrationBuilder.AddForeignKey(
                name: "FK_Prj_Timesheets_Sal_Customers_CustomerId",
                table: "Prj_Timesheets",
                column: "CustomerId",
                principalTable: "Sal_Customers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // Existing timesheets are in company currency and charge every billable hour worked
            migrationBuilder.Sql(@"UPDATE ""Prj_Timesheets"" SET ""ExchangeRate"" = 1;");
            migrationBuilder.Sql(@"UPDATE ""Prj_TimesheetDetails"" SET ""BillingHours"" = ""Hours"" WHERE ""IsBillable"";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Prj_Timesheets_Sal_Customers_CustomerId",
                table: "Prj_Timesheets");

            migrationBuilder.DropTable(
                name: "Sal_SalesInvoiceTimesheets");

            migrationBuilder.DropIndex(
                name: "IX_Prj_Timesheets_CustomerId",
                table: "Prj_Timesheets");

            migrationBuilder.DropIndex(
                name: "IX_Prj_TimesheetDetails_SalesInvoiceId",
                table: "Prj_TimesheetDetails");

            migrationBuilder.DropColumn(
                name: "Currency",
                table: "Prj_Timesheets");

            migrationBuilder.DropColumn(
                name: "CustomerId",
                table: "Prj_Timesheets");

            migrationBuilder.DropColumn(
                name: "ExchangeRate",
                table: "Prj_Timesheets");

            migrationBuilder.DropColumn(
                name: "PerBilled",
                table: "Prj_Timesheets");

            migrationBuilder.DropColumn(
                name: "TotalBilledAmount",
                table: "Prj_Timesheets");

            migrationBuilder.DropColumn(
                name: "TotalBilledHours",
                table: "Prj_Timesheets");

            migrationBuilder.DropColumn(
                name: "BillingHours",
                table: "Prj_TimesheetDetails");

            migrationBuilder.DropColumn(
                name: "IsCompleted",
                table: "Prj_TimesheetDetails");

            migrationBuilder.AlterColumn<decimal>(
                name: "TotalHours",
                table: "Prj_Timesheets",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,6)");

            migrationBuilder.AlterColumn<decimal>(
                name: "TotalBillableHours",
                table: "Prj_Timesheets",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,6)");

            migrationBuilder.AlterColumn<decimal>(
                name: "Hours",
                table: "Prj_TimesheetDetails",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,6)");
        }
    }
}
