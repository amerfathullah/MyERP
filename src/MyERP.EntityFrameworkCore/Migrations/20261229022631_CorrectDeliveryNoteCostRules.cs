using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <summary>
    /// Data only. Companies created through the app got delivery note rules that post cost of sales at
    /// the selling price (AmountSource 0, NetTotal) instead of what the goods cost (4, StockCostTotal).
    /// </summary>
    public partial class CorrectDeliveryNoteCostRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Only rules that still read as seeded, and only when both sides do: changing one side alone
            // would leave the company with entries that do not balance. FixedAccountId is not compared or
            // changed, because merging accounts rewrites it.
            migrationBuilder.Sql("""
                WITH seeded AS (
                    SELECT r."Id", r."CompanyId", r."IsDebit"
                    FROM "Acc_AccountingRules" r
                    WHERE r."DocumentType" = 'DeliveryNote'
                      AND r."AmountSource" = 0
                      AND r."IsActive" AND NOT r."IsDeleted"
                      AND ((r."Name" = 'DN DR COGS' AND r."IsDebit" AND r."AccountSource" = 4 AND r."SortOrder" = 1)
                        OR (r."Name" = 'DN CR Stock' AND NOT r."IsDebit" AND r."AccountSource" = 0 AND r."SortOrder" = 2))
                ), pairs AS (
                    SELECT "CompanyId"
                    FROM seeded
                    GROUP BY "CompanyId"
                    HAVING COUNT(*) = 2 AND COUNT(*) FILTER (WHERE "IsDebit") = 1
                )
                UPDATE "Acc_AccountingRules" t
                SET "AmountSource" = 4
                FROM seeded s
                JOIN pairs p ON p."CompanyId" = s."CompanyId"
                WHERE t."Id" = s."Id";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: which rules were corrected is not recorded, and the old amount was wrong.
        }
    }
}
