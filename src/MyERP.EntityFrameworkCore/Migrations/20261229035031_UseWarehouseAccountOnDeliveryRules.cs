using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <summary>
    /// Data only. The seeded delivery note rule credited one fixed stock account (AccountSource 0), so goods
    /// leaving a warehouse with its own account were taken off the company default instead. WarehouseStock (6)
    /// resolves the account per warehouse and gives the company default where a warehouse has none.
    /// </summary>
    public partial class UseWarehouseAccountOnDeliveryRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Only rules that still read as seeded. One pointed at an account other than the company's
            // default stock account was changed on purpose and stays.
            migrationBuilder.Sql("""
                UPDATE "Acc_AccountingRules" r
                SET "AccountSource" = 6
                FROM "AppCompanies" c
                WHERE c."Id" = r."CompanyId"
                  AND r."DocumentType" = 'DeliveryNote'
                  AND r."Name" IN ('DN CR Stock', 'DN - Credit Stock')
                  AND NOT r."IsDebit"
                  AND r."AccountSource" = 0 AND r."AmountSource" = 4 AND r."SortOrder" = 2
                  AND r."IsActive" AND NOT r."IsDeleted"
                  AND (r."FixedAccountId" IS NULL OR r."FixedAccountId" = c."DefaultInventoryAccountId");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: which rules were corrected is not recorded, and the old account was wrong.
        }
    }
}
