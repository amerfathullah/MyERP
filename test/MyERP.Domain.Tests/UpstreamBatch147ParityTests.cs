using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch147ParityTests
{
    [Theory]
    [InlineData(100, 100, 50, 0, true)]
    [InlineData(100, 100, 0, 50, true)]
    [InlineData(120, 100, 0, 0, true)]
    [InlineData(100, 100, 25, 25, false)]
    [InlineData(0, 0, 0, 0, false)]
    public void PeriodClosing_HasClosingBalance_KeepsForeignCurrencyRows_PR70630(
        decimal debit,
        decimal credit,
        decimal debitAc,
        decimal creditAc,
        bool expected)
    {
        PeriodClosingPostingService.HasClosingBalance(debit, credit, debitAc, creditAc)
            .ShouldBe(expected);
    }

    [Fact]
    public void Asset_AvailableForUseDate_RequiredWhenCalculateDepreciation_PR70038()
    {
        Should.Throw<BusinessException>(() =>
            Asset.ValidateAvailableForUseDateRequiredForDepreciation(true, null))
            .Data["detail"]!.ToString()!.ShouldContain("Available for use date is required");

        Should.NotThrow(() =>
            Asset.ValidateAvailableForUseDateRequiredForDepreciation(true, new DateTime(2026, 1, 15)));

        Should.NotThrow(() =>
            Asset.ValidateAvailableForUseDateRequiredForDepreciation(false, null));
    }

    [Fact]
    public void Asset_ManualDepreciationEntry_RequiresSubmitJournalEntryPermission_PR71377()
    {
        Should.NotThrow(() =>
            Asset.ValidateManualDepreciationEntryPermissions(true, true, true));

        Should.Throw<BusinessException>(() =>
            Asset.ValidateManualDepreciationEntryPermissions(true, true, false))
            .Data["detail"]!.ToString()!.ShouldContain("Submit permission on Journal Entry");

        Should.Throw<BusinessException>(() =>
            Asset.ValidateManualDepreciationEntryPermissions(false, true, true));

        Should.Throw<BusinessException>(() =>
            Asset.ValidateManualDepreciationEntryPermissions(true, false, true));
    }

    [Fact]
    public void SerialAndBatchBundle_AggregateUnconsolidatedPosReservedBatches_UsesStockQty_PR70644()
    {
        var wh1 = Guid.NewGuid();
        var batch1 = Guid.NewGuid();
        var batch2 = Guid.NewGuid();
        var bundle1 = Guid.NewGuid();

        var rows = new List<(Guid? BatchId, Guid WarehouseId, decimal StockQty, Guid? SerialAndBatchBundleId)>
        {
            // Row with bundle is collected in BundleIds and skipped from unbundled map even if BatchId is present
            (batch1, wh1, 24m, bundle1),
            // Legacy unbundled rows accumulate StockQty * -1
            (batch1, wh1, 12m, null),
            (batch1, wh1, -6m, null), // return adds back 6
            (batch2, wh1, 5m, null),
        };

        var (bundleIds, unbundled) = SerialAndBatchBundle.AggregateUnconsolidatedPosReservedBatches(rows);

        bundleIds.ShouldBe(new[] { bundle1 });
        unbundled[(batch1, wh1)].ShouldBe(-6m);
        unbundled[(batch2, wh1)].ShouldBe(-5m);

        // Filtered by batch1 only
        var (_, filtered) = SerialAndBatchBundle.AggregateUnconsolidatedPosReservedBatches(
            rows,
            new HashSet<Guid> { batch1 });
        filtered.Count.ShouldBe(1);
        filtered[(batch1, wh1)].ShouldBe(-6m);
    }

    [Fact]
    public void SalesInvoice_PosOrUpdateStock_BlocksDropshipItems_PR70641()
    {
        Should.Throw<BusinessException>(() =>
            SalesInvoice.ValidateDropshipItemsNotUpdatingStock(updateStock: false, isPos: true, hasDropshipItems: true))
            .Data["detail"]!.ToString()!.ShouldContain("drop shipping item");

        Should.Throw<BusinessException>(() =>
            SalesInvoice.ValidateDropshipItemsNotUpdatingStock(updateStock: true, isPos: false, hasDropshipItems: true));

        Should.NotThrow(() =>
            SalesInvoice.ValidateDropshipItemsNotUpdatingStock(updateStock: false, isPos: false, hasDropshipItems: true));

        Should.NotThrow(() =>
            SalesInvoice.ValidateDropshipItemsNotUpdatingStock(updateStock: true, isPos: true, hasDropshipItems: false));
    }
}
