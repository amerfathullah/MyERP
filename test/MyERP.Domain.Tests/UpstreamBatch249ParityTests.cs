using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.BackgroundJobs;
using MyERP.Assets.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch249ParityTests
{
    [Fact]
    public void Asset_ReDeriveWrittenDownValueRateIfUnchanged_FollowsSalvageAndPreservesManualRate_PR70558()
    {
        var asset = new Asset(Guid.NewGuid(), Guid.NewGuid(), "AST-249", "Lathe", new DateTime(2026, 1, 1), 10000m)
        {
            DepreciationMethod = DepreciationMethod.WrittenDownValue,
            UsefulLifeMonths = 60,
            FrequencyMonths = 12,
            ExpectedValueAfterUsefulLife = 1000m,
        };
        var initialDerived = Asset.CalculateWrittenDownValueRate(10000m, 1000m, 60);
        asset.DepreciationRate = initialDerived;
        asset.IsRateOfDepreciationEntered = false;

        // Salvage value changes from 1000 -> 2000 while user leaves DepreciationRate untouched -> must re-derive!
        asset.ExpectedValueAfterUsefulLife = 2000m;
        var updated = asset.ReDeriveWrittenDownValueRateIfUnchanged(
            previousRate: initialDerived,
            previousInitialBookValue: 10000m,
            previousSalvageValue: 1000m,
            previousUsefulLifeMonths: 60,
            previousRateWasEntered: false);

        updated.ShouldBeTrue();
        asset.DepreciationRate.ShouldBe(Asset.CalculateWrittenDownValueRate(10000m, 2000m, 60));
        asset.DepreciationRate.ShouldNotBe(initialDerived);

        // Manually entered rate (e.g. 25%) must NOT be overwritten when salvage value changes
        asset.DepreciationRate = 25m;
        asset.IsRateOfDepreciationEntered = true;
        asset.ExpectedValueAfterUsefulLife = 3000m;
        var manualUpdated = asset.ReDeriveWrittenDownValueRateIfUnchanged(
            previousRate: 25m,
            previousInitialBookValue: 10000m,
            previousSalvageValue: 2000m,
            previousUsefulLifeMonths: 60,
            previousRateWasEntered: true);

        manualUpdated.ShouldBeFalse();
        asset.DepreciationRate.ShouldBe(25m);
    }

    [Fact]
    public void DepreciationSchedulerJob_ShouldSkipWrittenOffFinanceBook_SkipsManualWrittenOffBookOnly_PR71823()
    {
        var companyId = Guid.NewGuid();
        var defaultBookId = Guid.NewGuid();
        var taxBookId = Guid.NewGuid();

        var asset = new Asset(Guid.NewGuid(), companyId, "AST-249-WO", "Forklift", new DateTime(2026, 1, 1), 10000m)
        {
            ExpectedValueAfterUsefulLife = 1000m,
            ValueAfterDepreciation = 1000m,
        };
        asset.Submit();
        asset.MarkFullyDepreciated();

        // Default book written down to salvage (1000 <= 1000) -> skip!
        asset.DepreciationDetails.Add(new AssetDepreciationDetail(
            Guid.NewGuid(), asset.Id, DepreciationMethod.StraightLine, 5, 12, 10000m, expectedValueAfterUsefulLife: 1000m)
        {
            FinanceBookId = defaultBookId,
            ValueAfterDepreciation = 1000m,
        });
        // Tax book still has depreciable value (4500 > 1000) -> must NOT skip!
        asset.DepreciationDetails.Add(new AssetDepreciationDetail(
            Guid.NewGuid(), asset.Id, DepreciationMethod.StraightLine, 5, 12, 10000m, expectedValueAfterUsefulLife: 1000m)
        {
            FinanceBookId = taxBookId,
            ValueAfterDepreciation = 4500m,
        });

        DepreciationSchedulerJob.ShouldSkipWrittenOffFinanceBook(asset, defaultBookId).ShouldBeTrue();
        DepreciationSchedulerJob.ShouldSkipWrittenOffFinanceBook(asset, taxBookId).ShouldBeFalse();
    }

    [Fact]
    public void BankClearanceAppService_ValidateBankClearanceSummaryAccountFilter_AllowsBankCashOnly_PR71522()
    {
        var companyId = Guid.NewGuid();
        var bank = new Account(Guid.NewGuid(), companyId, "1110", "Maybank", AccountType.Asset) { AccountSubType = AccountSubType.BankAccount };
        var cash = new Account(Guid.NewGuid(), companyId, "1100", "Cash", AccountType.Asset) { AccountSubType = AccountSubType.CashAccount };
        var groupBank = new Account(Guid.NewGuid(), companyId, "1100G", "Banks", AccountType.Asset) { AccountSubType = AccountSubType.BankAccount, IsGroup = true };
        var receivable = new Account(Guid.NewGuid(), companyId, "1200", "Debtors", AccountType.Asset) { AccountSubType = AccountSubType.AccountsReceivable };

        Should.NotThrow(() => BankClearanceAppService.ValidateBankClearanceSummaryAccountFilter(bank, bank.Id));
        Should.NotThrow(() => BankClearanceAppService.ValidateBankClearanceSummaryAccountFilter(cash, cash.Id));
        Should.Throw<BusinessException>(() => BankClearanceAppService.ValidateBankClearanceSummaryAccountFilter(groupBank, groupBank.Id));
        Should.Throw<BusinessException>(() => BankClearanceAppService.ValidateBankClearanceSummaryAccountFilter(receivable, receivable.Id));
        Should.Throw<BusinessException>(() => BankClearanceAppService.ValidateBankClearanceSummaryAccountFilter(null, Guid.NewGuid()));
    }

    [Fact]
    public void SalesOrderAndPurchaseOrder_Cancel_ResetsAdvancePaidAndBlocksClosedOrder_PR71915()
    {
        var companyId = Guid.NewGuid();
        var so = new SalesOrder(Guid.NewGuid(), companyId, Guid.NewGuid(), "SO-249", new DateTime(2026, 12, 1));
        so.AddItem(Guid.NewGuid(), "Item", 1m, 1000m, 0m);
        so.Submit();
        so.AdvancePaid = 400m;
        so.Cancel();
        so.AdvancePaid.ShouldBe(0m);

        // Closed SO cannot be cancelled and retains AdvancePaid
        var closedSo = new SalesOrder(Guid.NewGuid(), companyId, Guid.NewGuid(), "SO-249-C", new DateTime(2026, 12, 1));
        closedSo.AddItem(Guid.NewGuid(), "Item", 1m, 1000m, 0m);
        closedSo.Submit();
        closedSo.AdvancePaid = 400m;
        closedSo.Close();
        Should.Throw<BusinessException>(() => closedSo.Cancel());
        closedSo.AdvancePaid.ShouldBe(400m);

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, Guid.NewGuid(), "PO-249", new DateTime(2026, 12, 1));
        po.AddItem(Guid.NewGuid(), "Part", 1m, 800m, 0m);
        po.Submit();
        po.AdvancePaid = 300m;
        po.Cancel();
        po.AdvancePaid.ShouldBe(0m);
    }

    [Fact]
    public void PaymentEntry_ResolveReversePaymentReferenceExchangeRate_UsesPartySideRate_PR71837()
    {
        PaymentEntry.ResolveReversePaymentReferenceExchangeRate(PaymentType.Receive, sourceExchangeRate: 4.45m, targetExchangeRate: 1m)
            .ShouldBe(4.45m);
        PaymentEntry.ResolveReversePaymentReferenceExchangeRate(PaymentType.Pay, sourceExchangeRate: 1m, targetExchangeRate: 4.52m)
            .ShouldBe(4.52m);
        PaymentEntry.ResolveReversePaymentReferenceExchangeRate(PaymentType.Receive, sourceExchangeRate: 0m, targetExchangeRate: 4.52m)
            .ShouldBe(1m);
    }

    [Fact]
    public void StockReconciliation_ResolveFetchedRowSerialBatchMode_SetsFlagAndZeroesEmptyBatchRate_PR72111()
    {
        var (useFieldsBatch, rateEmptyBatch) = StockReconciliation.ResolveFetchedRowSerialBatchMode(
            batchNo: "B-100", serialNo: null, qty: 0m, valuationRate: 25m, hasBatchNo: true, userDefaultUseSerialBatchFields: false);
        useFieldsBatch.ShouldBeTrue();
        rateEmptyBatch.ShouldBe(0m);

        var (useFieldsSerial, rateSerial) = StockReconciliation.ResolveFetchedRowSerialBatchMode(
            batchNo: null, serialNo: "SN-100", qty: 1m, valuationRate: 120m, hasBatchNo: false, userDefaultUseSerialBatchFields: false);
        useFieldsSerial.ShouldBeTrue();
        rateSerial.ShouldBe(120m);

        var (useFieldsPlain, ratePlain) = StockReconciliation.ResolveFetchedRowSerialBatchMode(
            batchNo: null, serialNo: null, qty: 0m, valuationRate: 15m, hasBatchNo: false, userDefaultUseSerialBatchFields: false);
        useFieldsPlain.ShouldBeFalse();
        ratePlain.ShouldBe(15m);
    }
}
