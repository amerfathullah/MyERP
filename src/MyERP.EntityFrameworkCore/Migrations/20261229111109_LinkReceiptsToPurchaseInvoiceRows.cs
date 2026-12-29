using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class LinkReceiptsToPurchaseInvoiceRows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseInvoiceItemId",
                table: "Pur_PurchaseReceiptItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseReceiptItemId",
                table: "Pur_PurchaseReceiptItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseInvoiceItemId",
                table: "Pur_PurchaseInvoiceItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Pur_PurchaseReceiptItems_PurchaseInvoiceItemId",
                table: "Pur_PurchaseReceiptItems",
                column: "PurchaseInvoiceItemId");

            migrationBuilder.CreateIndex(
                name: "IX_Pur_PurchaseReceiptItems_PurchaseReceiptItemId",
                table: "Pur_PurchaseReceiptItems",
                column: "PurchaseReceiptItemId");

            migrationBuilder.CreateIndex(
                name: "IX_Pur_PurchaseInvoiceItems_PurchaseInvoiceItemId",
                table: "Pur_PurchaseInvoiceItems",
                column: "PurchaseInvoiceItemId");

            // Returns made so far were matched to their original by item. Tie each row to the original row in
            // the same place among the rows of that item, or to the first one when there are fewer.
            migrationBuilder.Sql("""
                UPDATE "Pur_PurchaseReceiptItems" t
                SET "PurchaseReceiptItemId" = m."OriginalRowId"
                FROM (
                    SELECT DISTINCT ON (r."Id") r."Id" AS "RowId", o."Id" AS "OriginalRowId"
                    FROM (
                        SELECT i."Id", i."ItemId", p."ReturnAgainstId",
                               ROW_NUMBER() OVER (PARTITION BY i."PurchaseReceiptId", i."ItemId" ORDER BY i."Idx", i."Id") AS "Place"
                        FROM "Pur_PurchaseReceiptItems" i
                        JOIN "Pur_PurchaseReceipts" p ON p."Id" = i."PurchaseReceiptId"
                        WHERE p."IsReturn" AND p."ReturnAgainstId" IS NOT NULL
                    ) r
                    JOIN (
                        SELECT i."Id", i."ItemId", i."PurchaseReceiptId",
                               ROW_NUMBER() OVER (PARTITION BY i."PurchaseReceiptId", i."ItemId" ORDER BY i."Idx", i."Id") AS "Place"
                        FROM "Pur_PurchaseReceiptItems" i
                    ) o ON o."PurchaseReceiptId" = r."ReturnAgainstId" AND o."ItemId" = r."ItemId"
                    ORDER BY r."Id", (o."Place" = r."Place") DESC, o."Place"
                ) m
                WHERE m."RowId" = t."Id";
                """);

            // Same for debit notes. One billed from a return receipt names that receipt's row, which the
            // original invoice does not have, and stays without a link as in ERPNext.
            migrationBuilder.Sql("""
                UPDATE "Pur_PurchaseInvoiceItems" t
                SET "PurchaseInvoiceItemId" = m."OriginalRowId"
                FROM (
                    SELECT DISTINCT ON (r."Id") r."Id" AS "RowId", o."Id" AS "OriginalRowId"
                    FROM (
                        SELECT i."Id", i."ItemId", i."PurchaseReceiptItemId", p."ReturnAgainstId",
                               ROW_NUMBER() OVER (PARTITION BY i."PurchaseInvoiceId", i."ItemId" ORDER BY i."Idx", i."Id") AS "Place"
                        FROM "Pur_PurchaseInvoiceItems" i
                        JOIN "Pur_PurchaseInvoices" p ON p."Id" = i."PurchaseInvoiceId"
                        WHERE p."IsReturn" AND p."ReturnAgainstId" IS NOT NULL
                    ) r
                    JOIN (
                        SELECT i."Id", i."ItemId", i."PurchaseReceiptItemId", i."PurchaseInvoiceId",
                               ROW_NUMBER() OVER (PARTITION BY i."PurchaseInvoiceId", i."ItemId" ORDER BY i."Idx", i."Id") AS "Place"
                        FROM "Pur_PurchaseInvoiceItems" i
                    ) o ON o."PurchaseInvoiceId" = r."ReturnAgainstId" AND o."ItemId" = r."ItemId"
                       AND (r."PurchaseReceiptItemId" IS NULL OR o."PurchaseReceiptItemId" = r."PurchaseReceiptItemId")
                    ORDER BY r."Id", (o."Place" = r."Place") DESC, o."Place"
                ) m
                WHERE m."RowId" = t."Id";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Pur_PurchaseReceiptItems_PurchaseInvoiceItemId",
                table: "Pur_PurchaseReceiptItems");

            migrationBuilder.DropIndex(
                name: "IX_Pur_PurchaseReceiptItems_PurchaseReceiptItemId",
                table: "Pur_PurchaseReceiptItems");

            migrationBuilder.DropIndex(
                name: "IX_Pur_PurchaseInvoiceItems_PurchaseInvoiceItemId",
                table: "Pur_PurchaseInvoiceItems");

            migrationBuilder.DropColumn(
                name: "PurchaseInvoiceItemId",
                table: "Pur_PurchaseReceiptItems");

            migrationBuilder.DropColumn(
                name: "PurchaseReceiptItemId",
                table: "Pur_PurchaseReceiptItems");

            migrationBuilder.DropColumn(
                name: "PurchaseInvoiceItemId",
                table: "Pur_PurchaseInvoiceItems");
        }
    }
}
