using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddSalesInvoicePayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Sal_SalesInvoicePayments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SalesInvoiceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Idx = table.Column<int>(type: "integer", nullable: false),
                    ModeOfPaymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    ModeName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,4)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Sal_SalesInvoicePayments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Sal_SalesInvoicePayments_Sal_SalesInvoices_SalesInvoiceId",
                        column: x => x.SalesInvoiceId,
                        principalTable: "Sal_SalesInvoices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Inv_RepostItemValuations_TenantId_CompanyId_PostingDate",
                table: "Inv_RepostItemValuations",
                columns: new[] { "TenantId", "CompanyId", "PostingDate" },
                filter: "\"Status\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_Acc_PaymentLedgerEntries_TenantId_CompanyId_PostingDate_Del~",
                table: "Acc_PaymentLedgerEntries",
                columns: new[] { "TenantId", "CompanyId", "PostingDate", "Delinked" });

            migrationBuilder.CreateIndex(
                name: "IX_Sal_SalesInvoicePayments_SalesInvoiceId",
                table: "Sal_SalesInvoicePayments",
                column: "SalesInvoiceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Sal_SalesInvoicePayments");

            migrationBuilder.DropIndex(
                name: "IX_Inv_RepostItemValuations_TenantId_CompanyId_PostingDate",
                table: "Inv_RepostItemValuations");

            migrationBuilder.DropIndex(
                name: "IX_Acc_PaymentLedgerEntries_TenantId_CompanyId_PostingDate_Del~",
                table: "Acc_PaymentLedgerEntries");
        }
    }
}
