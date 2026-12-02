using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class FixSharedChildFkShadowProperties : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsService",
                table: "Ast_AssetCapitalizationItems",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Data preservation: StockItems were persisted on the shadow FK (AssetCapitalizationId1),
            // ServiceItems on the real FK only. Backfill the new discriminator before dropping the shadow column.
            migrationBuilder.Sql(
                "UPDATE \"Ast_AssetCapitalizationItems\" SET \"IsService\" = TRUE WHERE \"AssetCapitalizationId1\" IS NULL;");

            migrationBuilder.DropForeignKey(
                name: "FK_Ast_AssetCapitalizationItems_Ast_AssetCapitalizations_Asse~1",
                table: "Ast_AssetCapitalizationItems");

            migrationBuilder.DropForeignKey(
                name: "FK_Hr_SalarySlipComponents_Hr_SalarySlips_SalarySlipId1",
                table: "Hr_SalarySlipComponents");

            migrationBuilder.DropIndex(
                name: "IX_Hr_SalarySlipComponents_SalarySlipId1",
                table: "Hr_SalarySlipComponents");

            migrationBuilder.DropIndex(
                name: "IX_Ast_AssetCapitalizationItems_AssetCapitalizationId1",
                table: "Ast_AssetCapitalizationItems");

            migrationBuilder.DropColumn(
                name: "SalarySlipId1",
                table: "Hr_SalarySlipComponents");

            migrationBuilder.DropColumn(
                name: "AssetCapitalizationId1",
                table: "Ast_AssetCapitalizationItems");

            migrationBuilder.AddColumn<Guid>(
                name: "ProjectId",
                table: "Sal_SalesOrderItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "BaseChangeAmount",
                table: "Sal_SalesInvoices",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "ChangeAmount",
                table: "Sal_SalesInvoices",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "PlcConversionRate",
                table: "Sal_BlanketOrders",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "PriceListCurrency",
                table: "Sal_BlanketOrders",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ProcessLossQty",
                table: "Pur_SubcontractingReceiptItems",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "ReferenceFinishedGoodRowId",
                table: "Pur_SubcontractingReceiptItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReturnedQty",
                table: "Pur_SubcontractingReceiptItems",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "SalesOrderItemId",
                table: "Pur_SubcontractingInwardOrderItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SubcontractingConversionFactor",
                table: "Pur_SubcontractingInwardOrderItems",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "Amount",
                table: "Pur_MaterialRequestItems",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "PriceListRate",
                table: "Pur_MaterialRequestItems",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "Rate",
                table: "Pur_MaterialRequestItems",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "RequestedQty",
                table: "Mfg_ProductionPlanMrItems",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "SkipUnchangedEntries",
                table: "Inv_RepostItemValuations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_Inv_StockEntryItems_TenantId_BatchId",
                table: "Inv_StockEntryItems",
                columns: new[] { "TenantId", "BatchId" },
                filter: "\"BatchId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Inv_StockEntryItems_TenantId_BatchId",
                table: "Inv_StockEntryItems");

            migrationBuilder.DropColumn(
                name: "ProjectId",
                table: "Sal_SalesOrderItems");

            migrationBuilder.DropColumn(
                name: "BaseChangeAmount",
                table: "Sal_SalesInvoices");

            migrationBuilder.DropColumn(
                name: "ChangeAmount",
                table: "Sal_SalesInvoices");

            migrationBuilder.DropColumn(
                name: "PlcConversionRate",
                table: "Sal_BlanketOrders");

            migrationBuilder.DropColumn(
                name: "PriceListCurrency",
                table: "Sal_BlanketOrders");

            migrationBuilder.DropColumn(
                name: "ProcessLossQty",
                table: "Pur_SubcontractingReceiptItems");

            migrationBuilder.DropColumn(
                name: "ReferenceFinishedGoodRowId",
                table: "Pur_SubcontractingReceiptItems");

            migrationBuilder.DropColumn(
                name: "ReturnedQty",
                table: "Pur_SubcontractingReceiptItems");

            migrationBuilder.DropColumn(
                name: "SalesOrderItemId",
                table: "Pur_SubcontractingInwardOrderItems");

            migrationBuilder.DropColumn(
                name: "SubcontractingConversionFactor",
                table: "Pur_SubcontractingInwardOrderItems");

            migrationBuilder.DropColumn(
                name: "Amount",
                table: "Pur_MaterialRequestItems");

            migrationBuilder.DropColumn(
                name: "PriceListRate",
                table: "Pur_MaterialRequestItems");

            migrationBuilder.DropColumn(
                name: "Rate",
                table: "Pur_MaterialRequestItems");

            migrationBuilder.DropColumn(
                name: "RequestedQty",
                table: "Mfg_ProductionPlanMrItems");

            migrationBuilder.DropColumn(
                name: "SkipUnchangedEntries",
                table: "Inv_RepostItemValuations");

            migrationBuilder.DropColumn(
                name: "IsService",
                table: "Ast_AssetCapitalizationItems");

            migrationBuilder.AddColumn<Guid>(
                name: "SalarySlipId1",
                table: "Hr_SalarySlipComponents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AssetCapitalizationId1",
                table: "Ast_AssetCapitalizationItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Hr_SalarySlipComponents_SalarySlipId1",
                table: "Hr_SalarySlipComponents",
                column: "SalarySlipId1");

            migrationBuilder.CreateIndex(
                name: "IX_Ast_AssetCapitalizationItems_AssetCapitalizationId1",
                table: "Ast_AssetCapitalizationItems",
                column: "AssetCapitalizationId1");

            migrationBuilder.AddForeignKey(
                name: "FK_Ast_AssetCapitalizationItems_Ast_AssetCapitalizations_Asse~1",
                table: "Ast_AssetCapitalizationItems",
                column: "AssetCapitalizationId1",
                principalTable: "Ast_AssetCapitalizations",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Hr_SalarySlipComponents_Hr_SalarySlips_SalarySlipId1",
                table: "Hr_SalarySlipComponents",
                column: "SalarySlipId1",
                principalTable: "Hr_SalarySlips",
                principalColumn: "Id");
        }
    }
}
