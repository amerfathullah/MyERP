using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Inventory.DomainServices;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Tax.DomainServices;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch303ParityTests
{
    #region PR #57964 — Allow disabled Sales Person inherited from source document

    [Fact]
    public async Task SetSalesTeamAsync_AllowsDisabledSalesPersonInheritedFromReturnAmendmentOrDeliveryNote()
    {
        var disabledSpId = Guid.NewGuid();
        var otherDisabledSpId = Guid.NewGuid();
        var originalSiId = Guid.NewGuid();
        var returnSiId = Guid.NewGuid();
        var amendedSiId = Guid.NewGuid();
        var dnId = Guid.NewGuid();
        var billedSiId = Guid.NewGuid();

        var disabledSp = new SalesPerson(disabledSpId, "Former Rep") { CommissionRate = 5m };
        disabledSp.Disable();
        var otherDisabledSp = new SalesPerson(otherDisabledSpId, "Unrelated Disabled Rep") { CommissionRate = 3m };
        otherDisabledSp.Disable();

        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        spRepo.GetListAsync(
                Arg.Any<Expression<Func<SalesPerson, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<SalesPerson, bool>>>().Compile();
                var list = new List<SalesPerson>();
                if (pred(disabledSp)) list.Add(disabledSp);
                if (pred(otherDisabledSp)) list.Add(otherDisabledSp);
                return Task.FromResult(list);
            });

        var existingSourceEntries = new List<SalesTeamEntry>
        {
            new SalesTeamEntry(Guid.NewGuid(), disabledSpId, "SalesInvoice", originalSiId, 100m, 1000m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), disabledSpId, "DeliveryNote", dnId, 100m, 1000m, 5m),
        };

        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetListAsync(
                Arg.Any<Expression<Func<SalesTeamEntry, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<SalesTeamEntry, bool>>>().Compile();
                return Task.FromResult(existingSourceEntries.FindAll(e => pred(e)));
            });

        var service = new SalesTeamService(spRepo, teamRepo);
        var inheritedRow = new[]
        {
            new SalesTeamAllocationInput { SalesPersonId = disabledSpId, AllocatedPercentage = 100m }
        };

        // 1. Return document inherits disabled sales person from original invoice
        var returnResult = await service.SetSalesTeamAsync(
            "SalesInvoice", returnSiId, -500m, inheritedRow,
            isReturn: true, returnAgainstId: originalSiId);
        returnResult.Count.ShouldBe(1);
        returnResult[0].SalesPersonId.ShouldBe(disabledSpId);

        // 2. Amended document inherits disabled sales person from amended_from invoice
        var amendedResult = await service.SetSalesTeamAsync(
            "SalesInvoice", amendedSiId, 1000m, inheritedRow,
            amendedFromId: originalSiId);
        amendedResult.Count.ShouldBe(1);

        // 3. Sales Invoice billing an already-delivered Delivery Note inherits its disabled sales person
        var dnBilledResult = await service.SetSalesTeamAsync(
            "SalesInvoice", billedSiId, 1000m, inheritedRow,
            deliveryNoteIds: new[] { dnId });
        dnBilledResult.Count.ShouldBe(1);

        // 4. Newly assigning a different disabled sales person NOT on the source still throws
        var newDisabledRow = new[]
        {
            new SalesTeamAllocationInput { SalesPersonId = otherDisabledSpId, AllocatedPercentage = 100m }
        };
        await Should.ThrowAsync<BusinessException>(() => service.SetSalesTeamAsync(
            "SalesInvoice", returnSiId, -500m, newDisabledRow,
            isReturn: true, returnAgainstId: originalSiId));
    }

    #endregion

    #region PR #62530 — Base rounded total consistency & round-off GL account currency

    [Fact]
    public void CalculateConsistentBaseRoundedTotals_KeepsBaseTotalsAlignedWithLedger()
    {
        // Case 1: Transaction currency has rounding adjustment -> base_rounding_adjustment = base_rounded_total - base_grand_total
        var (baseRounded1, baseAdj1) = TaxesAndTotalsService.CalculateConsistentBaseRoundedTotals(
            roundedTotal: 100m,
            roundingAdjustment: 0.40m,
            baseGrandTotal: 448.15m,
            exchangeRate: 4.50m,
            basePrecision: 2);

        baseRounded1.ShouldBe(450.00m);
        baseAdj1.ShouldBe(1.85m); // 450.00 - 448.15 (exact balance with base_grand_total)

        // Case 2: Transaction currency did NOT round (roundingAdjustment == 0), row-wise baseGrandTotal differs slightly
        var (baseRounded2, baseAdj2) = TaxesAndTotalsService.CalculateConsistentBaseRoundedTotals(
            roundedTotal: 100m,
            roundingAdjustment: 0m,
            baseGrandTotal: 449.99m,
            exchangeRate: 4.50m,
            basePrecision: 2);

        baseAdj2.ShouldBe(0m);
        baseRounded2.ShouldBe(449.99m); // Tied to base_grand_total + base_rounding_adjustment instead of 450.00

        // Round-off GL account currency resolution
        TaxesAndTotalsService.ResolveRoundOffAccountCurrencyAmount("MYR", "MYR", 1.85m, 0.40m)
            .ShouldBe(1.85m);
        TaxesAndTotalsService.ResolveRoundOffAccountCurrencyAmount("USD", "MYR", 1.85m, 0.40m)
            .ShouldBe(0.40m);
    }

    #endregion

    #region PR #65702 — Shift later balances across a batch stock reconciliation

    [Fact]
    public void DoesStockReconciliationResetEntryBalance_OnlyResetsMatchingBatches()
    {
        StockRepostGuardService.IsBatchStockReconciliation(hasBatchNo: false, batchNo: null).ShouldBeFalse();
        StockRepostGuardService.IsBatchStockReconciliation(hasBatchNo: true, batchNo: null).ShouldBeTrue();
        StockRepostGuardService.IsBatchStockReconciliation(hasBatchNo: false, batchNo: "B-001").ShouldBeTrue();

        // Non-batch Stock Reconciliation resets warehouse balance for any entry
        StockRepostGuardService.DoesStockReconciliationResetEntryBalance(
            recoHasBatchNo: false,
            recoBatchNo: null,
            recoBundleBatchNos: null,
            entryBatchNo: "B-001",
            entryBundleBatchNos: null).ShouldBeTrue();

        // Batch Stock Reconciliation counting B-002 does NOT reset balance for B-001 (B-001 shifts past it)
        StockRepostGuardService.DoesStockReconciliationResetEntryBalance(
            recoHasBatchNo: true,
            recoBatchNo: null,
            recoBundleBatchNos: new[] { "B-002" },
            entryBatchNo: "B-001",
            entryBundleBatchNos: null).ShouldBeFalse();

        // Batch Stock Reconciliation counting B-001 DOES reset balance for an entry carrying B-001 in its bundle
        StockRepostGuardService.DoesStockReconciliationResetEntryBalance(
            recoHasBatchNo: true,
            recoBatchNo: null,
            recoBundleBatchNos: new[] { "B-001", "B-003" },
            entryBatchNo: null,
            entryBundleBatchNos: new[] { "B-002", "B-001" }).ShouldBeTrue();
    }

    #endregion
}
