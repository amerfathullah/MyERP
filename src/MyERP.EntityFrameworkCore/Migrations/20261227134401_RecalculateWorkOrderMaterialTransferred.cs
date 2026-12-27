using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class RecalculateWorkOrderMaterialTransferred : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // MaterialTransferred used to add up raw-material quantities and left the order at Not Started. It now
            // holds the finished-good quantity the transfers cover, which limits production, so recompute it for
            // orders with posted transfers. Mirrors WorkOrderManager.CalculateMaterialTransferredForManufacturing
            // (EntryType 3 = Material Transfer for Manufacture, entry Status 3 = Posted) and
            // WorkOrder.SetMaterialTransferred (1, 2, 8, 9 = awaiting start, 3 = In Process).
            migrationBuilder.Sql("""
                WITH transfers AS (
                    SELECT e."Id", e."WorkOrderId", e."JobCardId", e."IsAdditionalTransferEntry", e."FgCompletedQty", e."PostingDate"
                    FROM "Inv_StockEntries" e
                    LEFT JOIN "Mfg_JobCards" jc ON jc."Id" = e."JobCardId"
                    WHERE e."EntryType" = 3 AND e."Status" = 3 AND NOT e."IsReturn" AND NOT e."IsDeleted"
                      AND e."WorkOrderId" IS NOT NULL AND NOT COALESCE(jc."IsCorrective", FALSE)
                ),
                stated AS (
                    SELECT "WorkOrderId",
                           COALESCE(SUM("FgCompletedQty") FILTER (WHERE "JobCardId" IS NULL AND NOT "IsAdditionalTransferEntry"), 0) AS qty,
                           BOOL_AND("JobCardId" IS NULL AND ("IsAdditionalTransferEntry" OR "FgCompletedQty" > 0)) AS every_entry_states_it,
                           MIN("PostingDate") AS first_date
                    FROM transfers GROUP BY "WorkOrderId"
                ),
                required AS (
                    SELECT "WorkOrderId", "ItemId", SUM("RequiredQuantity") AS qty
                    FROM "Mfg_WorkOrderItems"
                    WHERE NOT "IsAdditionalItem" AND "RequiredQuantity" > 0
                    GROUP BY "WorkOrderId", "ItemId"
                ),
                moved AS (
                    SELECT t."WorkOrderId",
                           CASE WHEN i."OriginalItemId" IS NOT NULL
                                 AND NOT EXISTS (SELECT 1 FROM "Mfg_WorkOrderItems" r WHERE r."WorkOrderId" = t."WorkOrderId" AND r."ItemId" = i."ItemId")
                                 AND EXISTS (SELECT 1 FROM "Mfg_WorkOrderItems" r WHERE r."WorkOrderId" = t."WorkOrderId" AND r."ItemId" = i."OriginalItemId")
                                THEN i."OriginalItemId" ELSE i."ItemId" END AS item_id,
                           SUM(CASE WHEN i."ConversionFactor" > 0 THEN i."Quantity" * i."ConversionFactor" ELSE i."Quantity" END) AS qty,
                           BOOL_OR(i."MaterialRequestItemId" IS NOT NULL) AS requested
                    FROM transfers t JOIN "Inv_StockEntryItems" i ON i."StockEntryId" = t."Id"
                    GROUP BY 1, 2
                ),
                covered AS (
                    SELECT r."WorkOrderId", MIN(COALESCE(m.qty, 0) / r.qty) AS fraction
                    FROM required r LEFT JOIN moved m ON m."WorkOrderId" = r."WorkOrderId" AND m.item_id = r."ItemId"
                    GROUP BY r."WorkOrderId"
                ),
                result AS (
                    SELECT w."Id", s.first_date,
                           ROUND(CASE WHEN (s.every_entry_states_it AND s.qty > 0) OR c.fraction IS NULL THEN s.qty
                                      ELSE GREATEST(LEAST(c.fraction, 1) * w."Quantity", s.qty) END, 4) AS qty,
                           EXISTS (SELECT 1 FROM moved m WHERE m."WorkOrderId" = w."Id" AND m.requested) AS requested
                    FROM "Mfg_WorkOrders" w
                    JOIN stated s ON s."WorkOrderId" = w."Id"
                    LEFT JOIN covered c ON c."WorkOrderId" = w."Id"
                    WHERE NOT w."SkipTransfer"
                )
                UPDATE "Mfg_WorkOrders" w
                SET "MaterialTransferred" = r.qty,
                    "ActualStartDate" = CASE WHEN w."Status" IN (1, 2, 8, 9) AND (r.qty > 0 OR r.requested)
                                             THEN COALESCE(w."ActualStartDate", r.first_date) ELSE w."ActualStartDate" END,
                    "Status" = CASE WHEN w."Status" IN (1, 2, 8, 9) AND (r.qty > 0 OR r.requested) THEN 3 ELSE w."Status" END
                FROM result r
                WHERE r."Id" = w."Id";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Data only: the former raw-material totals are not restored.
        }
    }
}
