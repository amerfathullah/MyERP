using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

public class UpstreamBatch139ParityTests
{
    [Fact]
    public void TransactionValidation_BlocksReceivableAndPayableAccountsInIncomeExpenseTaxRows()
    {
        // Per ERPNext PR #66608: Receivable and Payable accounts cannot be used as Income, Expense, or Tax accounts.
        var recvEx = Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateAccountIsNotPartyAccount(
                rowIdx: 1, accountLabel: "Debtors - CO", AccountSubType.AccountsReceivable, context: "Income"));
        recvEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (recvEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Receivable account and cannot be used as Income Account");

        var payEx = Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateAccountIsNotPartyAccount(
                rowIdx: 2, accountLabel: "Creditors - CO", AccountSubType.AccountsPayable, context: "Taxes and Charges"));
        payEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (payEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Payable account and cannot be used as Taxes and Charges Account");

        Should.NotThrow(() =>
            TransactionValidationService.ValidateAccountIsNotPartyAccount(
                rowIdx: 1, accountLabel: "Sales - CO", AccountSubType.OperatingRevenue, context: "Income"));
        Should.NotThrow(() =>
            TransactionValidationService.ValidateAccountIsNotPartyAccount(
                rowIdx: 1, accountLabel: "SST Payable - CO", AccountSubType.TaxPayable, context: "Taxes and Charges"));
    }

    [Fact]
    public async Task StockValuation_StandaloneReturnUsesWarehouseValuationRateAndWeightedBundleRate()
    {
        // Per ERPNext PR #71492: external standalone return on FIFO item values at warehouse valuation
        // rate (not FIFO queue front layer), and bundle components average across matching packed rows.
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var item = new Item(itemId, companyId, "FIFO-ITEM", "FIFO Item", ItemType.Goods)
        {
            ValuationMethod = ValuationMethod.FIFO,
        };

        var queue = new FifoValuation(isLifo: false);
        queue.AddStock(1m, 10m);
        queue.AddStock(1m, 30m); // FIFO queue front = 10, warehouse avg valuation rate = 20

        var prevSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, warehouseId,
            new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            quantityChange: 1m, valuationRate: 20m, balanceQuantity: 2m, balanceValue: 40m)
        {
            StockQueue = queue.Serialize(),
        };

        var ledgerRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        ledgerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { prevSle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(itemId).Returns(Task.FromResult<Item?>(item));
        var settingProvider = Substitute.For<ISettingProvider>();

        var svc = new StockValuationService(ledgerRepo, itemRepo, settingProvider);

        var fifoQueueRate = await svc.GetOutgoingValuationRateAsync(
            itemId, warehouseId, qty: 1m, postingDate: new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));
        fifoQueueRate.ShouldBe(10m);

        var standaloneValuationRate = await svc.GetOutgoingValuationRateAsync(
            itemId, warehouseId, qty: 1m, postingDate: new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
            batchId: null, serialAndBatchBundleId: null, excludeVoucherId: null, useValuationRate: true);
        standaloneValuationRate.ShouldBe(20m);

        // Bundle component qty-weighted incoming rate across duplicate packed rows
        StockValuationService.ComputeStandaloneBundleComponentIncomingRate(
            new[] { (Qty: 2m, IncomingRate: 10m), (Qty: 3m, IncomingRate: 20m) }).ShouldBe(16m);
        StockValuationService.ComputeStandaloneBundleComponentIncomingRate(
            Array.Empty<(decimal, decimal)>()).ShouldBeNull();
    }

    [Fact]
    public void PricingRule_ResolvePricingRuleUom_MatchesAncestorsAndTemplateWithExactUom()
    {
        // Per ERPNext PR #70591: match Item Group ancestors and Item Variant templates while
        // requiring the row's UOM to match the transaction row UOM.
        var rootGroupId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var templateItemId = Guid.NewGuid();
        var variantItemId = Guid.NewGuid();

        var groupTargets = new[]
        {
            (TargetId: rootGroupId, Uom: (string?)"Box"),
            (TargetId: childGroupId, Uom: (string?)"Nos"),
        };

        PricingRuleApplicationService.ResolvePricingRuleUom(
            PricingRuleApplyOn.ItemGroup,
            itemUom: "Box",
            ruleTargets: groupTargets,
            itemGroupId: childGroupId,
            itemGroupAncestorIds: new[] { rootGroupId }).ShouldBe("Box");

        PricingRuleApplicationService.ResolvePricingRuleUom(
            PricingRuleApplyOn.ItemGroup,
            itemUom: "Carton",
            ruleTargets: groupTargets,
            itemGroupId: childGroupId,
            itemGroupAncestorIds: new[] { rootGroupId }).ShouldBeNull();

        var itemTargets = new[]
        {
            (TargetId: templateItemId, Uom: (string?)"Kg"),
        };

        PricingRuleApplicationService.ResolvePricingRuleUom(
            PricingRuleApplyOn.ItemCode,
            itemUom: "Kg",
            ruleTargets: itemTargets,
            itemId: variantItemId,
            variantOfItemId: templateItemId).ShouldBe("Kg");

        PricingRuleApplicationService.ResolvePricingRuleUom(
            PricingRuleApplyOn.ItemCode,
            itemUom: "Gram",
            ruleTargets: itemTargets,
            itemId: variantItemId,
            variantOfItemId: templateItemId).ShouldBeNull();
    }
}
