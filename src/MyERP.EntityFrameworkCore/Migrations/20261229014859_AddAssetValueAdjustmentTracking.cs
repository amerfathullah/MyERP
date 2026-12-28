using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddAssetValueAdjustmentTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsDisposalEntry",
                table: "Ast_DepreciationScheduleEntries",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<decimal>(
                name: "DepreciationRate",
                table: "Ast_Assets",
                type: "numeric(9,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(5,2)");

            migrationBuilder.AddColumn<Guid>(
                name: "DisposalJournalEntryId",
                table: "Ast_Assets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsRateOfDepreciationEntered",
                table: "Ast_Assets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "ValueAdjustmentAmount",
                table: "Ast_Assets",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "IsRateOfDepreciationEntered",
                table: "Ast_AssetDepreciationDetails",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "ValueAdjustmentAmount",
                table: "Ast_AssetDepreciationDetails",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            // The amount was only kept in memory before, so rebuild it from submitted adjustments
            // (Status 1). Assets involved in a split are left at zero: their share is not recorded.
            migrationBuilder.Sql("""
                UPDATE "Ast_AssetDepreciationDetails" d
                SET "ValueAdjustmentAmount" = s.total
                FROM (
                    SELECT a."AssetId", a."FinanceBookId", SUM(a."DifferenceAmount") AS total
                    FROM "Ast_AssetValueAdjustments" a
                    WHERE a."Status" = 1 AND NOT a."IsDeleted"
                    GROUP BY a."AssetId", a."FinanceBookId"
                ) s
                WHERE d."AssetId" = s."AssetId"
                  AND d."FinanceBookId" IS NOT DISTINCT FROM s."FinanceBookId"
                  AND NOT EXISTS (
                      SELECT 1 FROM "Ast_Assets" x
                      WHERE (x."Id" = d."AssetId" AND x."SplitFromAssetId" IS NOT NULL)
                         OR x."SplitFromAssetId" = d."AssetId");
                """);

            migrationBuilder.Sql("""
                UPDATE "Ast_Assets" t
                SET "ValueAdjustmentAmount" = s.total
                FROM (
                    SELECT a."AssetId", SUM(a."DifferenceAmount") AS total
                    FROM "Ast_AssetValueAdjustments" a
                    WHERE a."Status" = 1 AND NOT a."IsDeleted"
                    GROUP BY a."AssetId"
                ) s
                WHERE t."Id" = s."AssetId"
                  AND t."SplitFromAssetId" IS NULL
                  AND NOT EXISTS (SELECT 1 FROM "Ast_Assets" x WHERE x."SplitFromAssetId" = t."Id")
                  AND NOT EXISTS (SELECT 1 FROM "Ast_AssetDepreciationDetails" d WHERE d."AssetId" = t."Id");
                """);

            // The header follows the row without a finance book, or the only row there is.
            migrationBuilder.Sql("""
                UPDATE "Ast_Assets" t
                SET "ValueAdjustmentAmount" = d."ValueAdjustmentAmount"
                FROM "Ast_AssetDepreciationDetails" d
                WHERE d."AssetId" = t."Id"
                  AND d."ValueAdjustmentAmount" <> 0
                  AND (d."FinanceBookId" IS NULL
                       OR NOT EXISTS (
                           SELECT 1 FROM "Ast_AssetDepreciationDetails" o
                           WHERE o."AssetId" = d."AssetId" AND o."Id" <> d."Id"));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsDisposalEntry",
                table: "Ast_DepreciationScheduleEntries");

            migrationBuilder.DropColumn(
                name: "DisposalJournalEntryId",
                table: "Ast_Assets");

            migrationBuilder.DropColumn(
                name: "IsRateOfDepreciationEntered",
                table: "Ast_Assets");

            migrationBuilder.DropColumn(
                name: "ValueAdjustmentAmount",
                table: "Ast_Assets");

            migrationBuilder.DropColumn(
                name: "IsRateOfDepreciationEntered",
                table: "Ast_AssetDepreciationDetails");

            migrationBuilder.DropColumn(
                name: "ValueAdjustmentAmount",
                table: "Ast_AssetDepreciationDetails");

            migrationBuilder.AlterColumn<decimal>(
                name: "DepreciationRate",
                table: "Ast_Assets",
                type: "numeric(5,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(9,4)");
        }
    }
}
