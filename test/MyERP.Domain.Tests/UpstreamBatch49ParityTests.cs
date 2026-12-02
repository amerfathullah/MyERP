using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Sales;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for upstream ERPNext PR #70337 (Work Order stock reservation fixes:
/// Production Plan fallback when plan holds no reserved stock, alternative-item WIP reservation
/// &amp; consumption by VoucherDetailId, and row-specific Sales Order finished-goods reservation)
/// plus granular authorization policies on Sales Order report services.
/// </summary>
public class UpstreamBatch49ParityTests
{
    private static (StockReservationManager Manager, List<StockReservationEntry> Sres, List<Bin> Bins) CreateManager()
    {
        var sres = new List<StockReservationEntry>();
        var bins = new List<Bin>();
        var sles = new List<StockLedgerEntry>();

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(_ => Task.FromResult(sres.AsQueryable()));
        sreRepo.InsertAsync(Arg.Any<StockReservationEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var e = ci.Arg<StockReservationEntry>();
                sres.Add(e);
                return Task.FromResult(e);
            });
        sreRepo.UpdateAsync(Arg.Any<StockReservationEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<StockReservationEntry>()));

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(_ => Task.FromResult(bins.AsQueryable()));

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(_ => Task.FromResult(sles.AsQueryable()));

        return (new StockReservationManager(sreRepo, binRepo, sleRepo), sres, bins);
    }

    [Fact]
    public async Task Pr70337_WorkOrderLinkedToProductionPlanWithNoReservedStock_ReservesAvailableStockDirectly()
    {
        var (manager, sres, bins) = CreateManager();
        var companyId = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var rmItemId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var srcWarehouseId = Guid.NewGuid();

        var bin = new Bin(Guid.NewGuid(), rmItemId, srcWarehouseId) { ActualQty = 20m };
        bins.Add(bin);

        var wo = new WorkOrder(Guid.NewGuid(), companyId, "WO-0001", fgItemId, bomId, 5m)
        {
            ProductionPlanId = planId,
            ReserveStock = true,
        };
        var reqItem = new WorkOrderItem(Guid.NewGuid(), wo.Id, rmItemId, "Raw Steel", 10m)
        {
            SourceWarehouseId = srcWarehouseId,
        };
        wo.RequiredItems.Add(reqItem);
        wo.Submit();

        // Production Plan has NO reserved stock -> Work Order must reserve available stock directly
        await manager.ReserveOrTransferForWorkOrderAsync(wo);

        sres.Count.ShouldBe(1);
        sres[0].VoucherType.ShouldBe("WorkOrder");
        sres[0].VoucherId.ShouldBe(wo.Id);
        sres[0].VoucherDetailId.ShouldBe(reqItem.Id);
        sres[0].ReservedQty.ShouldBe(10m);
        reqItem.StockReservedQty.ShouldBe(10m);
    }

    [Fact]
    public async Task Pr70337_WorkOrderLinkedToProductionPlanWithPartialReservedStock_HandsOffAndReservesRemainder()
    {
        var (manager, sres, bins) = CreateManager();
        var companyId = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var rmItemId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var srcWarehouseId = Guid.NewGuid();

        bins.Add(new Bin(Guid.NewGuid(), rmItemId, srcWarehouseId) { ActualQty = 20m });

        var planSre = new StockReservationEntry(
            Guid.NewGuid(), companyId, rmItemId, srcWarehouseId, "ProductionPlan", planId, 4m, voucherQty: 4m);
        planSre.Submit();
        sres.Add(planSre);

        var wo = new WorkOrder(Guid.NewGuid(), companyId, "WO-0002", fgItemId, bomId, 5m)
        {
            ProductionPlanId = planId,
            ReserveStock = true,
        };
        var reqItem = new WorkOrderItem(Guid.NewGuid(), wo.Id, rmItemId, "Raw Steel", 10m)
        {
            SourceWarehouseId = srcWarehouseId,
        };
        wo.RequiredItems.Add(reqItem);
        wo.Submit();

        await manager.ReserveOrTransferForWorkOrderAsync(wo);

        var woSres = sres.Where(s => s.VoucherType == "WorkOrder" && s.VoucherId == wo.Id && s.Status == DocumentStatus.Submitted).ToList();
        woSres.Sum(s => s.ReservedQty).ShouldBe(10m);
        reqItem.StockReservedQty.ShouldBe(10m);
    }

    [Fact]
    public async Task Pr70337_AlternativeItemTransferredForWorkOrder_ReservesInWipAndConsumesByVoucherDetailId()
    {
        var (manager, sres, _) = CreateManager();
        var companyId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var woItemId = Guid.NewGuid();
        var originalItemId = Guid.NewGuid();
        var alternativeItemId = Guid.NewGuid();
        var wipWarehouseId = Guid.NewGuid();
        var transferSeId = Guid.NewGuid();
        var transferSeItemId = Guid.NewGuid();

        // Transfer alternative item to WIP -> WIP reservation holds alternativeItemId but links to original woItemId
        var wipSre = await manager.ReserveTransferredAlternativeItemInWipAsync(
            companyId, woId, woItemId, alternativeItemId, wipWarehouseId, 6m, transferSeId, transferSeItemId);
        wipSre.ShouldNotBeNull();
        wipSre!.ItemId.ShouldBe(alternativeItemId);
        wipSre.VoucherDetailId.ShouldBe(woItemId);
        wipSre.ReservedQty.ShouldBe(6m);

        // Consuming by woItemId (even when caller passes originalItemId) updates ConsumedQty on the alternative-item WIP SRE
        var consumed = await manager.ApplyWorkOrderConsumptionAsync(
            woId, originalItemId, wipWarehouseId, 4m, batchId: null, workOrderItemId: woItemId);
        consumed.Length.ShouldBe(1);
        consumed[0].ConsumedQty.ShouldBe(4m);
        wipSre.ConsumedQty.ShouldBe(4m);

        // Reverting restores ConsumedQty back to 0
        await manager.RevertWorkOrderConsumptionAsync(
            woId, originalItemId, wipWarehouseId, 4m, batchId: null, workOrderItemId: woItemId);
        wipSre.ConsumedQty.ShouldBe(0m);
    }

    [Fact]
    public async Task Pr70337_SalesOrderFinishedGoodsReservation_IsolatesReservedQtyPerSalesOrderItemRow()
    {
        var (manager, sres, _) = CreateManager();
        var companyId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var fgWarehouseId = Guid.NewGuid();
        var soRow1Id = Guid.NewGuid();
        var soRow2Id = Guid.NewGuid();

        var row1Sre = new StockReservationEntry(
            Guid.NewGuid(), companyId, fgItemId, fgWarehouseId, "SalesOrder", soId, 5m, voucherQty: 5m)
        {
            VoucherDetailId = soRow1Id,
        };
        row1Sre.Submit();
        sres.Add(row1Sre);

        var row1Reserved = await manager.GetVoucherDetailReservedQtyAsync("SalesOrder", soId, soRow1Id);
        var row2Reserved = await manager.GetVoucherDetailReservedQtyAsync("SalesOrder", soId, soRow2Id);

        row1Reserved.ShouldBe(5m);
        row2Reserved.ShouldBe(0m);
    }

    [Fact]
    public void AuthHardening_SalesOrderReportServicesRequireSalesOrdersPermission()
    {
        AssertClassPolicy(typeof(PaymentTermsStatusForSalesOrderAppService), MyERPPermissions.SalesOrders.Default);
        AssertClassPolicy(typeof(PendingSoItemsForPurchaseRequestAppService), MyERPPermissions.SalesOrders.Default);
    }

    private static void AssertClassPolicy(Type serviceType, string expectedPolicy)
    {
        var policies = serviceType
            .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Select(a => a.Policy)
            .ToList();
        policies.ShouldContain(expectedPolicy, $"{serviceType.Name} must require {expectedPolicy}");
    }
}
