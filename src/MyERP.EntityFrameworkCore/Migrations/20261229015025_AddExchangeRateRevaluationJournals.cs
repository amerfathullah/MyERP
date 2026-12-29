using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddExchangeRateRevaluationJournals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AutoErrFrequency",
                table: "AppCompanies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "UnrealizedExchangeGainLossAccountId",
                table: "AppCompanies",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "GainLossBooked",
                table: "Acc_ExchangeRateRevaluations",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "GainLossUnbooked",
                table: "Acc_ExchangeRateRevaluations",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "CurrentExchangeRate",
                table: "Acc_ExchangeRateRevaluationEntries",
                type: "numeric(18,9)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "NewBalanceInAccountCurrency",
                table: "Acc_ExchangeRateRevaluationEntries",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "ZeroBalance",
                table: "Acc_ExchangeRateRevaluationEntries",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Receivable and payable legs of documents named no party before this version. Without it their
            // balances fall outside party reports and cannot be revalued per party.
            migrationBuilder.Sql("""
                UPDATE "Acc_JournalEntryLines" l
                SET "PartyType" = 'Customer', "PartyId" = d."CustomerId"
                FROM "Acc_JournalEntries" j, "Sal_SalesInvoices" d, "Acc_Accounts" a
                WHERE l."JournalEntryId" = j."Id" AND a."Id" = l."AccountId" AND l."PartyId" IS NULL
                  AND j."ReferenceType" = 'SalesInvoice' AND j."ReferenceId" = d."Id"
                  AND a."AccountSubType" = 14;

                UPDATE "Acc_JournalEntryLines" l
                SET "PartyType" = 'Supplier', "PartyId" = d."SupplierId"
                FROM "Acc_JournalEntries" j, "Pur_PurchaseInvoices" d, "Acc_Accounts" a
                WHERE l."JournalEntryId" = j."Id" AND a."Id" = l."AccountId" AND l."PartyId" IS NULL
                  AND j."ReferenceType" = 'PurchaseInvoice' AND j."ReferenceId" = d."Id"
                  AND a."AccountSubType" = 22;

                UPDATE "Acc_JournalEntryLines" l
                SET "PartyType" = d."PartyType", "PartyId" = d."PartyId"
                FROM "Acc_JournalEntries" j, "Acc_PaymentEntries" d, "Acc_Accounts" a
                WHERE l."JournalEntryId" = j."Id" AND a."Id" = l."AccountId" AND l."PartyId" IS NULL
                  AND j."ReferenceType" = 'PaymentEntry' AND j."ReferenceId" = d."Id"
                  AND d."PartyId" IS NOT NULL AND a."AccountSubType" IN (14, 22);

                -- Revaluations saved before these columns existed.
                UPDATE "Acc_ExchangeRateRevaluationEntries"
                SET "ZeroBalance" = ("BalanceInAccountCurrency" = 0 OR "CurrentBalanceInCompanyCurrency" = 0),
                    "CurrentExchangeRate" = CASE WHEN "BalanceInAccountCurrency" = 0 THEN 0
                        ELSE ROUND("CurrentBalanceInCompanyCurrency" / "BalanceInAccountCurrency", 9) END,
                    "NewBalanceInAccountCurrency" = CASE
                        WHEN "BalanceInAccountCurrency" = 0 OR "CurrentBalanceInCompanyCurrency" = 0 THEN 0
                        ELSE "BalanceInAccountCurrency" END;

                UPDATE "Acc_ExchangeRateRevaluations" r
                SET "GainLossBooked" = t.booked, "GainLossUnbooked" = t.unbooked
                FROM (
                    SELECT "ExchangeRateRevaluationId" AS id,
                        COALESCE(SUM("GainLoss") FILTER (WHERE "ZeroBalance"), 0) AS booked,
                        COALESCE(SUM("GainLoss") FILTER (WHERE NOT "ZeroBalance"), 0) AS unbooked
                    FROM "Acc_ExchangeRateRevaluationEntries"
                    GROUP BY "ExchangeRateRevaluationId") t
                WHERE r."Id" = t.id;

                -- Exchange gain/loss moves company currency only.
                UPDATE "Acc_JournalEntryLines" l
                SET "AccountCurrency" = d."CurrencyCode", "AmountInAccountCurrency" = 0
                FROM "Acc_JournalEntries" j, "Acc_PaymentEntries" d, "Acc_Accounts" a
                WHERE l."JournalEntryId" = j."Id" AND a."Id" = l."AccountId" AND l."AccountCurrency" IS NULL
                  AND j."ReferenceType" = 'PaymentEntry' AND j."ReferenceId" = d."Id"
                  AND j."VoucherType" = 13 AND a."AccountSubType" IN (14, 22);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoErrFrequency",
                table: "AppCompanies");

            migrationBuilder.DropColumn(
                name: "UnrealizedExchangeGainLossAccountId",
                table: "AppCompanies");

            migrationBuilder.DropColumn(
                name: "GainLossBooked",
                table: "Acc_ExchangeRateRevaluations");

            migrationBuilder.DropColumn(
                name: "GainLossUnbooked",
                table: "Acc_ExchangeRateRevaluations");

            migrationBuilder.DropColumn(
                name: "CurrentExchangeRate",
                table: "Acc_ExchangeRateRevaluationEntries");

            migrationBuilder.DropColumn(
                name: "NewBalanceInAccountCurrency",
                table: "Acc_ExchangeRateRevaluationEntries");

            migrationBuilder.DropColumn(
                name: "ZeroBalance",
                table: "Acc_ExchangeRateRevaluationEntries");
        }
    }
}
