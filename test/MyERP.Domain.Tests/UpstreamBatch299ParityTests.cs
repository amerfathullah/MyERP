using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch299ParityTests
{
    #region PR #70585 — Product Bundle Balance fractional qty calculation

    [Theory]
    [InlineData(1.2, 0.4, 3)]
    [InlineData(0.3, 0.1, 3)]
    [InlineData(1.5, 0.4, 3)]
    [InlineData(0.39, 0.4, 0)]
    [InlineData(0, 0.4, 0)]
    [InlineData(-2.0, 0.4, 0)]
    [InlineData(5.0, 0, 0)]
    [InlineData(5.0, -1.0, 0)]
    public void CalculateComponentBundleQty_HandlesFractionalDecimalDivisionWithoutFloatLoss(
        decimal actualQty,
        decimal minimumQty,
        decimal expectedBundleQty)
    {
        var result = ProductBundleDecompositionService.CalculateComponentBundleQty(actualQty, minimumQty);
        result.ShouldBe(expectedBundleQty);
    }

    [Fact]
    public void CalculateBundleBalance_TakesMinimumAcrossComponents_AndZeroWhenEmpty()
    {
        var compA = Guid.NewGuid();
        var compB = Guid.NewGuid();

        var balance = ProductBundleDecompositionService.CalculateBundleBalance(new[]
        {
            new BundleComponentStockInput(compA, ActualQty: 1.2m, MinimumQty: 0.4m), // 3 bundles
            new BundleComponentStockInput(compB, ActualQty: 2.5m, MinimumQty: 0.5m), // 5 bundles
        });

        balance.AvailableBundleQty.ShouldBe(3m);
        balance.Components.Count.ShouldBe(2);
        balance.Components[0].BundleQty.ShouldBe(3m);
        balance.Components[1].BundleQty.ShouldBe(5m);

        var emptyBalance = ProductBundleDecompositionService.CalculateBundleBalance(Array.Empty<BundleComponentStockInput>());
        emptyBalance.AvailableBundleQty.ShouldBe(0m);
        emptyBalance.Components.ShouldBeEmpty();
    }

    #endregion

    #region PR #71904 & PR #71907 — Delivery Note batch settlement, return SO exclusion, & unchanged write guard

    [Fact]
    public void BuildDeliveryNoteInvoicedQtyMap_ExcludesSoBillingOnReturns_AndScopesSettledReturnsToOwnRows()
    {
        var soItemId = Guid.NewGuid();
        var deliveryRowId = Guid.NewGuid();
        var returnRowId = Guid.NewGuid();
        var siblingReturnRowId = Guid.NewGuid();

        var soInvoicedMap = new Dictionary<Guid, decimal> { [soItemId] = 5m };
        var sharedSettledMap = new Dictionary<Guid, decimal>
        {
            [returnRowId] = 2m,
            [siblingReturnRowId] = 4m,
        };

        // Regular delivery receives SO billing and ignores settled return map
        var deliveryMap = DeliveryNoteBillingStatusService.BuildDeliveryNoteInvoicedQtyMap(
            isReturn: false,
            rows: new[]
            {
                new DeliveryNoteBillingRow(deliveryRowId, 5m, 0m, 1m, 100m, 500m, 0m, SalesOrderItemId: soItemId)
            },
            salesOrderInvoicedQtyBySoItemId: soInvoicedMap,
            settledReturnQtyByRowId: sharedSettledMap);

        deliveryMap.ShouldContainKeyAndValue(deliveryRowId, 5m);
        deliveryMap.ShouldNotContainKey(siblingReturnRowId);

        // Return DN never receives SO-level billing and reads ONLY its own returnRowId from sharedSettledMap
        var returnMap = DeliveryNoteBillingStatusService.BuildDeliveryNoteInvoicedQtyMap(
            isReturn: true,
            rows: new[]
            {
                new DeliveryNoteBillingRow(returnRowId, -2m, 0m, 1m, 100m, -200m, 0m, SalesOrderItemId: soItemId)
            },
            salesOrderInvoicedQtyBySoItemId: soInvoicedMap,
            settledReturnQtyByRowId: sharedSettledMap);

        returnMap.Count.ShouldBe(1);
        returnMap[returnRowId].ShouldBe(-2m);
        returnMap.ShouldNotContainKey(siblingReturnRowId);
    }

    [Fact]
    public async Task GetSettledReturnQtyBatchAsync_ReadsRepositoriesOnceAcrossSiblingDeliveries()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var soItemId = Guid.NewGuid();

        var dn1 = new DeliveryNote(Guid.NewGuid(), companyId, customerId, whId, "DN-001", new DateTime(2026, 12, 1));
        dn1.AddItem(itemId, "Widget", 5m, 100m, 0m, salesOrderItemId: soItemId);
        dn1.Submit();
        dn1.Items[0].BilledQty = 3m;

        var ret1 = new DeliveryNote(Guid.NewGuid(), companyId, customerId, whId, "DN-RET-001", new DateTime(2026, 12, 2))
        {
            IsReturn = true,
            ReturnAgainstId = dn1.Id
        };
        ret1.AddItem(itemId, "Widget", -2m, 100m, 0m, salesOrderItemId: soItemId);
        ret1.Items[0].OriginalDeliveryNoteItemId = dn1.Items[0].Id;
        ret1.Submit();

        var dn2 = new DeliveryNote(Guid.NewGuid(), companyId, customerId, whId, "DN-002", new DateTime(2026, 12, 3));
        dn2.AddItem(itemId, "Widget", 4m, 100m, 0m, salesOrderItemId: soItemId);
        dn2.Submit();
        dn2.Items[0].BilledQty = 2m;

        var ret2 = new DeliveryNote(Guid.NewGuid(), companyId, customerId, whId, "DN-RET-002", new DateTime(2026, 12, 4))
        {
            IsReturn = true,
            ReturnAgainstId = dn2.Id
        };
        ret2.AddItem(itemId, "Widget", -2m, 100m, 0m, salesOrderItemId: soItemId);
        ret2.Items[0].OriginalDeliveryNoteItemId = dn2.Items[0].Id;
        ret2.Submit();

        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { dn1, ret1, dn2, ret2 }.AsQueryable()));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync().Returns(Task.FromResult(Array.Empty<SalesInvoice>().AsQueryable()));

        var svc = new DeliveryNoteBillingStatusService(dnRepo, siRepo);
        var settled = await svc.GetSettledReturnQtyBatchAsync(new[] { dn1.Id, dn2.Id });

        settled[ret1.Items[0].Id].ShouldBe(2m);
        settled[ret2.Items[0].Id].ShouldBe(2m);
        await dnRepo.Received(1).WithDetailsAsync();
        await siRepo.Received(1).WithDetailsAsync();
    }

    [Theory]
    [InlineData(false, 100, "Completed", 100, "Completed", true)]
    [InlineData(true, 100, "Completed", 100, "Completed", false)]
    [InlineData(false, 50, "To Bill", 100, "Completed", false)]
    [InlineData(false, 100, "To Bill", 100, "Completed", false)]
    public void ShouldSkipBillingStatusWrite_SkipsOnlyWhenUnchangedAndNotUpdatingModified(
        bool updateModified,
        decimal prevPerBilled,
        string prevStatus,
        decimal newPerBilled,
        string newStatus,
        bool expectedSkip)
    {
        DeliveryNoteBillingStatusService
            .ShouldSkipBillingStatusWrite(updateModified, prevPerBilled, prevStatus, newPerBilled, newStatus)
            .ShouldBe(expectedSkip);
    }

    #endregion
}
