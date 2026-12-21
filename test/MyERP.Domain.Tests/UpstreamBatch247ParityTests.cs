using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch247ParityTests
{
    [Fact]
    public void DeferredAccounting_WalkPeriods_SkipsPeriodWhoseBaseAmountRoundsToZeroAtGlPrecision_PR71590()
    {
        // Weak transaction currency (e.g. 100 units across 3 months = 33.33/mo) converted at tiny FX rate so
        // total baseNetAmount = 0.004m: each period's baseAmount rounds to 0.00 at glPrecision=2.
        // Schedule must skip zero-base periods and advance cleanly without stalling or emitting 0-GL rows.
        var schedule = DeferredAccountingService.ProjectSchedule(
            serviceStartDate: new DateTime(2026, 1, 1),
            serviceEndDate: new DateTime(2026, 3, 31),
            serviceStopDate: null,
            netAmount: 100m,
            baseNetAmount: 0.004m,
            basedOn: "Days",
            postingDate: new DateTime(2026, 3, 31),
            glPrecision: 2);

        schedule.ShouldBeEmpty();

        // With baseNetAmount = 0.01m across 3 months: Jan/Feb round to 0.00 (skipped, advancing cursor),
        // Mar (final period) absorbs the full 0.01m base amount.
        var tinyTotalSchedule = DeferredAccountingService.ProjectSchedule(
            serviceStartDate: new DateTime(2026, 1, 1),
            serviceEndDate: new DateTime(2026, 3, 31),
            serviceStopDate: null,
            netAmount: 300m,
            baseNetAmount: 0.01m,
            basedOn: "Days",
            postingDate: new DateTime(2026, 3, 31),
            glPrecision: 2);

        tinyTotalSchedule.Count.ShouldBe(1);
        tinyTotalSchedule[0].End.ShouldBe(new DateTime(2026, 3, 31));
        tinyTotalSchedule[0].BaseAmount.ShouldBe(0.01m);
        tinyTotalSchedule[0].IsLast.ShouldBeTrue();
    }

    [Fact]
    public async Task DeferredAccounting_BookWithFaultIsolation_StopsOnlyFailedRowAndRollsBackOnlyFailedPosting_PR71570_PR71589()
    {
        var companyId = Guid.NewGuid();
        var incomeAccountId = Guid.NewGuid();
        var deferredAccountId = Guid.NewGuid();
        var invoice1Id = Guid.NewGuid();
        var invoice2Id = Guid.NewGuid();
        var failingRowId = Guid.NewGuid();
        var siblingRowId = Guid.NewGuid();
        var otherInvoiceRowId = Guid.NewGuid();

        var company = new Company(companyId, "Deferred Iso Co")
        {
            DefaultIncomeAccountId = incomeAccountId,
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();

        companyRepo.GetAsync(companyId).Returns(Task.FromResult(company));
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<FiscalYear> { fy }.AsQueryable()));

        var inserted = new List<JournalEntry>();
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(callInfo =>
            {
                var je = callInfo.Arg<JournalEntry>();
                inserted.Add(je);
                return Task.FromResult(je);
            });

        var service = new DeferredAccountingService(jeRepo, siRepo, piRepo, fyRepo, companyRepo);
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazyProvider = Substitute.For<Volo.Abp.DependencyInjection.IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IRepository<AccountsSettings, Guid>>().Returns((IRepository<AccountsSettings, Guid>?)null);
        service.LazyServiceProvider = lazyProvider;

        var plan = new List<DeferredBookingEntry>
        {
            // Failing row period 1 -> fails in savepoint; period 2 of same row MUST be skipped
            new()
            {
                InvoiceId = invoice1Id, InvoiceNumber = "SI-001", RowId = failingRowId, ItemId = Guid.NewGuid(),
                Description = "Bad Row", DeferredAccountId = deferredAccountId,
                PostingDate = new DateTime(2026, 1, 31), Amount = 100m, BaseAmount = 100m, CurrencyCode = "MYR"
            },
            new()
            {
                InvoiceId = invoice1Id, InvoiceNumber = "SI-001", RowId = failingRowId, ItemId = Guid.NewGuid(),
                Description = "Bad Row", DeferredAccountId = deferredAccountId,
                PostingDate = new DateTime(2026, 2, 28), Amount = 100m, BaseAmount = 100m, CurrencyCode = "MYR"
            },
            // Sibling row on SAME invoice -> must STILL book!
            new()
            {
                InvoiceId = invoice1Id, InvoiceNumber = "SI-001", RowId = siblingRowId, ItemId = Guid.NewGuid(),
                Description = "Good Sibling Row", DeferredAccountId = deferredAccountId,
                PostingDate = new DateTime(2026, 1, 31), Amount = 200m, BaseAmount = 200m, CurrencyCode = "MYR"
            },
            // Other invoice -> must STILL book!
            new()
            {
                InvoiceId = invoice2Id, InvoiceNumber = "SI-002", RowId = otherInvoiceRowId, ItemId = Guid.NewGuid(),
                Description = "Other Invoice Row", DeferredAccountId = deferredAccountId,
                PostingDate = new DateTime(2026, 1, 31), Amount = 300m, BaseAmount = 300m, CurrencyCode = "MYR"
            }
        };

        var rolledBackCount = 0;
        var result = await service.BookWithFaultIsolationAsync(
            plan,
            companyId,
            tenantId: null,
            isRevenue: true,
            executeEntryIsolated: async (entry, post) =>
            {
                var snapshot = inserted.Count;
                try
                {
                    await post();
                    if (entry.RowId == failingRowId)
                    {
                        throw new InvalidOperationException("Simulated downstream posting failure");
                    }
                }
                catch
                {
                    // Savepoint rollback: discard ONLY this entry's insert, keeping earlier/later postings intact
                    while (inserted.Count > snapshot)
                        inserted.RemoveAt(inserted.Count - 1);
                    rolledBackCount++;
                    throw;
                }
            });

        result.HasErrors.ShouldBeTrue();
        result.Failures.Count.ShouldBe(1);
        result.Failures[0].RowId.ShouldBe(failingRowId);
        result.SkippedCount.ShouldBe(1); // Period 2 of failingRowId skipped
        result.BookedCount.ShouldBe(2);  // siblingRowId + otherInvoiceRowId succeeded
        rolledBackCount.ShouldBe(1);
        inserted.Count.ShouldBe(2);
        inserted.Select(j => j.Lines.First().ReferenceDetailId).ShouldBe(new Guid?[] { siblingRowId, otherInvoiceRowId });
    }

    [Fact]
    public void DeferredAccounting_ResolveDeferredRevenueDiscountAllocation_KeepsDiscountOutOfDeferredAccount_PR70222()
    {
        var incomeAccountId = Guid.NewGuid();
        var deferredAccountId = Guid.NewGuid();

        // Standard deferred invoice with discount accounting: gross 1000, discount 100, net 900.
        // Deferred revenue credits only 900; the 100 discount added back credits incomeAccountId;
        // item discount entry offsets incomeAccountId directly.
        var normal = DeferredAccountingService.ResolveDeferredRevenueDiscountAllocation(
            enableDeferredRevenue: true,
            incomeAccountId: incomeAccountId,
            deferredRevenueAccountId: deferredAccountId,
            effectiveItemAccountId: deferredAccountId,
            grossAmount: 1000m,
            grossBaseAmount: 1000m,
            netAmount: 900m,
            baseNetAmount: 900m,
            reversesDiscountInDeferredRevenue: false);

        normal.DiscountOffsetAccountId.ShouldBe(incomeAccountId);
        normal.CreditEntries.Count.ShouldBe(2);
        normal.CreditEntries[0].ShouldBe(new DeferredRevenueGlCreditSplit(deferredAccountId, 900m, 900m));
        normal.CreditEntries[1].ShouldBe(new DeferredRevenueGlCreditSplit(incomeAccountId, 100m, 100m));

        // Legacy invoice detection: original GL credited deferred account with 1000 while base_net_amount sum was 900
        var reversesLegacy = DeferredAccountingService.ReversesDiscountInDeferredRevenue(
            isReturn: true,
            rowPostsToDeferredAccount: true,
            deferredRevenueAccountId: deferredAccountId,
            originalPostedDeferredCreditNet: 1000m,
            originalDeferredItemsBaseNetSum: 900m);
        reversesLegacy.ShouldBeTrue();

        var legacyReturn = DeferredAccountingService.ResolveDeferredRevenueDiscountAllocation(
            enableDeferredRevenue: true,
            incomeAccountId: incomeAccountId,
            deferredRevenueAccountId: deferredAccountId,
            effectiveItemAccountId: deferredAccountId,
            grossAmount: -1000m,
            grossBaseAmount: -1000m,
            netAmount: -900m,
            baseNetAmount: -900m,
            reversesDiscountInDeferredRevenue: reversesLegacy);

        legacyReturn.DiscountOffsetAccountId.ShouldBe(deferredAccountId);
        legacyReturn.CreditEntries.Count.ShouldBe(1);
        legacyReturn.CreditEntries[0].ShouldBe(new DeferredRevenueGlCreditSplit(deferredAccountId, -1000m, -1000m));
    }

    [Fact]
    public void BankReconciliation_ValidateBankOrCashAccountFilter_RejectsInvalidAccounts_PR71534()
    {
        var companyId = Guid.NewGuid();
        var otherCompanyId = Guid.NewGuid();

        var validBank = new Account(Guid.NewGuid(), companyId, "1110", "Maybank", AccountType.Asset)
        {
            AccountSubType = AccountSubType.BankAccount,
            IsActive = true,
            IsGroup = false,
        };
        var validCash = new Account(Guid.NewGuid(), companyId, "1100", "Petty Cash", AccountType.Asset)
        {
            AccountSubType = AccountSubType.CashAccount,
            IsActive = true,
            IsGroup = false,
        };

        Should.NotThrow(() => BankReconciliationAppService.ValidateBankOrCashAccountFilter(validBank, companyId, validBank.Id));
        Should.NotThrow(() => BankReconciliationAppService.ValidateBankOrCashAccountFilter(validCash, companyId, validCash.Id));

        // Non-Bank/Cash (e.g. Debtors / Receivable)
        var debtors = new Account(Guid.NewGuid(), companyId, "1200", "Debtors", AccountType.Asset)
        {
            AccountSubType = AccountSubType.AccountsReceivable,
        };
        Should.Throw<BusinessException>(() => BankReconciliationAppService.ValidateBankOrCashAccountFilter(debtors, companyId, debtors.Id));

        // Group bank account
        var groupBank = new Account(Guid.NewGuid(), companyId, "1100G", "Bank Accounts", AccountType.Asset)
        {
            AccountSubType = AccountSubType.BankAccount,
            IsGroup = true,
        };
        Should.Throw<BusinessException>(() => BankReconciliationAppService.ValidateBankOrCashAccountFilter(groupBank, companyId, groupBank.Id));

        // Disabled bank account
        var inactiveBank = new Account(Guid.NewGuid(), companyId, "1111", "Old Bank", AccountType.Asset)
        {
            AccountSubType = AccountSubType.BankAccount,
            IsActive = false,
        };
        Should.Throw<BusinessException>(() => BankReconciliationAppService.ValidateBankOrCashAccountFilter(inactiveBank, companyId, inactiveBank.Id));

        // Wrong company
        var otherCompanyBank = new Account(Guid.NewGuid(), otherCompanyId, "1112", "Other Co Bank", AccountType.Asset)
        {
            AccountSubType = AccountSubType.BankAccount,
        };
        Should.Throw<BusinessException>(() => BankReconciliationAppService.ValidateBankOrCashAccountFilter(otherCompanyBank, companyId, otherCompanyBank.Id));

        // Missing account
        Should.Throw<BusinessException>(() => BankReconciliationAppService.ValidateBankOrCashAccountFilter(null, companyId, Guid.NewGuid()));
    }

    [Fact]
    public void SerialBatchBundle_StockReconciliationCancel_DoesNotIgnoreRemovedSerialsAndNamesLaterTransactions_PR72314()
    {
        // Stock Reconciliation originally had [SN-1, SN-2] and reconciled down to [SN-1] (removing SN-2).
        // On cancel, ONLY kept serial [SN-1] is ignored; removed serial [SN-2] must NOT be ignored so
        // later transactions using SN-2 block the cancel!
        var (ignoreSerials, _) = SerialBatchBundleValidationService.GetIgnoredSerialsAndBatchesForStockReconciliation(
            hasSerialNo: true,
            hasBatchNo: false,
            isCancelled: true,
            currentBundleSerialNos: new[] { "SN-1", "SN-2" },
            newBundleSerialNos: new[] { "SN-1" });

        ignoreSerials.ShouldContain("SN-1");
        ignoreSerials.ShouldNotContain("SN-2");

        // When cancel already cleared row's new bundle link, fallback inward bundle supplies kept serials (commit 9e0e7ecdca)
        var (fallbackIgnore, _) = SerialBatchBundleValidationService.GetIgnoredSerialsAndBatchesForStockReconciliation(
            hasSerialNo: true,
            hasBatchNo: false,
            isCancelled: true,
            currentBundleSerialNos: new[] { "SN-1", "SN-2" },
            newBundleSerialNos: null,
            fallbackInwardBundleSerialNos: new[] { "SN-1" });

        fallbackIgnore.ShouldContain("SN-1");
        fallbackIgnore.ShouldNotContain("SN-2");

        // Error message distinguishes cancel vs backdated vs Stock Reconciliation and names the later transactions
        var cancelMsg = SerialBatchBundleValidationService.BuildFutureTransactionErrorMessage(
            hasSerialNo: true,
            isCancelled: true,
            futureEntries: new[] { ("SN-2", "Stock Entry", "MAT-STE-2026-0001") });
        cancelMsg.ShouldContain("cannot cancel");
        cancelMsg.ShouldContain("SN-2 in Stock Entry MAT-STE-2026-0001");

        var backdateMsg = SerialBatchBundleValidationService.BuildFutureTransactionErrorMessage(
            hasSerialNo: false,
            isCancelled: false,
            futureEntries: new[] { ("BATCH-01", "Delivery Note", "MAT-DN-2026-0004") });
        backdateMsg.ShouldContain("backdated transaction");
        backdateMsg.ShouldContain("BATCH-01 in Delivery Note MAT-DN-2026-0004");

        var recoMsg = SerialBatchBundleValidationService.BuildFutureTransactionErrorMessage(
            hasSerialNo: true,
            isCancelled: true,
            futureEntries: new[] { ("SN-2", "Stock Reconciliation", "MAT-RECO-2026-0002") });
        recoMsg.ShouldContain("stock reconciliation exists for future dates");
        recoMsg.ShouldContain("SN-2 in Stock Reconciliation MAT-RECO-2026-0002");
    }

    [Fact]
    public void SalesInvoice_SetLoyaltyAmountBeforeTotals_SetsRedemptionBeforeTotalsAndSkipsConsolidated_PR71713()
    {
        var invoice = new SalesInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "SI-LOY-247", new DateTime(2026, 12, 20));
        invoice.ExchangeRate = 4m;

        var amount = invoice.SetLoyaltyAmountBeforeTotals(
            redeemLoyaltyPoints: true,
            loyaltyPointsToRedeem: 200,
            conversionFactor: 0.5m); // 100 MYR base / 4 FX = 25 USD

        amount.ShouldBe(25m);
        invoice.LoyaltyPointsRedeemed.ShouldBe(200);
        invoice.LoyaltyRedemptionAmount.ShouldBe(25m);

        // Consolidated invoice must not overwrite loyalty amount
        var consolidated = new SalesInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "SI-CONS-247", new DateTime(2026, 12, 20))
        {
            IsConsolidated = true,
            LoyaltyRedemptionAmount = 10m,
        };
        consolidated.SetLoyaltyAmountBeforeTotals(true, 500, 1m).ShouldBe(10m);
        consolidated.LoyaltyRedemptionAmount.ShouldBe(10m);
    }

    [Fact]
    public void PurchaseInvoice_CalculateInvoicedQtyByPurchaseReceiptItem_ExcludesReceiptNeutralDebitNotes_PR72158()
    {
        var prItemId = Guid.NewGuid();
        var map = PurchaseInvoice.CalculateInvoicedQtyByPurchaseReceiptItem(new[]
        {
            // Submitted PI invoiced 10 units
            (prItemId, 10m, IsSubmitted: true, IsReturn: false, UpdateBilledAmountInPurchaseReceipt: false),
            // Submitted receipt-neutral debit note (-4 units, UpdateBilledAmountInPurchaseReceipt = false) -> MUST be excluded
            (prItemId, -4m, IsSubmitted: true, IsReturn: true, UpdateBilledAmountInPurchaseReceipt: false),
            // Submitted debit note touching receipt (-2 units, UpdateBilledAmountInPurchaseReceipt = true) -> included
            (prItemId, -2m, IsSubmitted: true, IsReturn: true, UpdateBilledAmountInPurchaseReceipt: true),
            // Draft PI -> excluded
            (prItemId, 5m, IsSubmitted: false, IsReturn: false, UpdateBilledAmountInPurchaseReceipt: false),
        });

        map[prItemId].ShouldBe(8m);
    }
}
