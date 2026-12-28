using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddInvoiceDiscountBasisAndPurchaseTaxRule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ApplyDiscountOn",
                table: "Sal_SalesInvoices",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApplyDiscountOn",
                table: "Pur_PurchaseInvoices",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            // Companies were seeded without a tax leg for purchases, so a purchase invoice with tax could not
            // balance. Add it wherever the expense leg takes the net total and nothing takes the tax.
            // (AccountSource 5 = TaxPayable, AmountSource 0 = NetTotal, 1 = GrandTotal, 2 = TaxAmount)
            migrationBuilder.Sql("""
                INSERT INTO "Acc_AccountingRules"
                    ("Id", "TenantId", "CompanyId", "Name", "DocumentType", "IsDebit", "AccountSource", "AmountSource",
                     "FixedAccountId", "SortOrder", "IsActive", "ExtraProperties", "ConcurrencyStamp", "CreationTime", "IsDeleted")
                SELECT gen_random_uuid(), c."TenantId", c."Id", 'PI DR Tax', 'PurchaseInvoice', TRUE, 5, 2,
                       COALESCE(c."DefaultTaxPayableAccountId",
                                (SELECT s."FixedAccountId" FROM "Acc_AccountingRules" s
                                 WHERE s."CompanyId" = c."Id" AND s."DocumentType" = 'SalesInvoice' AND s."AmountSource" = 2
                                   AND s."IsActive" AND NOT s."IsDeleted"
                                 ORDER BY s."SortOrder" LIMIT 1)),
                       3, TRUE, '{}', REPLACE(gen_random_uuid()::text, '-', ''), NOW() AT TIME ZONE 'UTC', FALSE
                FROM "AppCompanies" c
                WHERE NOT c."IsDeleted"
                  AND EXISTS (SELECT 1 FROM "Acc_AccountingRules" r
                              WHERE r."CompanyId" = c."Id" AND r."DocumentType" = 'PurchaseInvoice'
                                AND r."IsDebit" AND r."AmountSource" = 0 AND r."IsActive" AND NOT r."IsDeleted")
                  AND NOT EXISTS (SELECT 1 FROM "Acc_AccountingRules" r
                                  WHERE r."CompanyId" = c."Id" AND r."DocumentType" = 'PurchaseInvoice'
                                    AND r."IsDebit" AND r."AmountSource" IN (1, 2) AND r."IsActive" AND NOT r."IsDeleted");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApplyDiscountOn",
                table: "Sal_SalesInvoices");

            migrationBuilder.DropColumn(
                name: "ApplyDiscountOn",
                table: "Pur_PurchaseInvoices");
        }
    }
}
