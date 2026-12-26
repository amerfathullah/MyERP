using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 289 upstream ERPNext fixes:
/// - PR #72741 (job_card.py / job_card.js): allow Job Card completed quantity within overproduction percentage when pending/loss are zero
/// - PR #72734 (stock/utils.py / stock_ledger_entry.py): name both warehouse and item code in group warehouse error
/// - PR #72680 (subcontracting_controller.py): allow subcontract return against a Closed Subcontracting Order without reopening it
/// - PR #72519 (stock_entry.py): name the Additional Costs row missing an Expense Account on submit under perpetual inventory
/// - PR #72554 (bom.py): warn on BOM submit when operating cost has no Default Operating Cost Account under perpetual inventory
/// - PR #72498 (batch_wise_balance_history.py): expand child warehouses for group warehouse filter and apply warehouse_type only without warehouse
/// </summary>
public class UpstreamBatch289ParityTests
{
    #region PR #72741 — Job Card Overproduction Within Percentage

    [Fact]
    public void JobCard_ValidateAccountedQuantities_AllowsOverproductionWithinPercentageAndBlocksWithLossOrPending_PR72741()
    {
        var jc = new JobCard(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), forQuantity: 10m, sequenceId: 1);
        jc.Start();
        jc.AddTimeLog(DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow, completedQty: 12m);

        // 20% overproduction -> max 12 allowed when pendingQty == 0 and processLossQty == 0
        Should.NotThrow(() => jc.ValidateAccountedQuantities(overproductionPercentage: 20m));

        // 10% overproduction -> max 11; 12 must throw
        var exOver = Should.Throw<BusinessException>(() => jc.ValidateAccountedQuantities(overproductionPercentage: 10m));
        exOver.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Tracking semi-finished goods disallows overproduction
        Should.Throw<BusinessException>(() => jc.ValidateAccountedQuantities(overproductionPercentage: 20m, trackSemiFinishedGoods: true));

        // Recording process loss alongside overproduction must throw
        jc.SetProcessLossQty(1m);
        Should.Throw<BusinessException>(() => jc.ValidateAccountedQuantities(overproductionPercentage: 20m));
    }

    #endregion

    #region PR #72734 — Group Warehouse Error Names Both Warehouse and Item

    [Fact]
    public async Task StockEntryManager_ValidateWarehouses_IncludesWarehouseAndItemCodeInGroupWarehouseError_PR72734()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(itemId).Returns(new Item(itemId, companyId, "ITEM-GRP-01", "Group Test Item", ItemType.Goods));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId).Returns(new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true });

        var manager = new StockEntryManager(whRepo, itemRepo, null!);
        var entry = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.MaterialReceipt, DateTime.UtcNow);
        entry.AddItem(itemId, quantity: 5m, targetWarehouseId: groupWhId);

        var ex = await Should.ThrowAsync<BusinessException>(() => manager.ValidateWarehousesAsync(entry));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock);
        (ex.Data["warehouseName"]?.ToString() ?? string.Empty).ShouldBe("All Warehouses");
        (ex.Data["itemCode"]?.ToString() ?? string.Empty).ShouldBe("ITEM-GRP-01");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("All Warehouses");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("ITEM-GRP-01");
    }

    #endregion

    #region PR #72680 — Allow Subcontract Return Against Closed Subcontracting Order

    [Fact]
    public async Task SubcontractingManager_ValidateReceiptAgainstOrder_BlocksNormalReceiptOnClosedOrderButAllowsReturn_PR72680()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var scoId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();

        var sco = new SubcontractingOrder(scoId, companyId, "SCO-CLOSED-01", DateTime.UtcNow, supplierId);
        sco.AddItem(new SubcontractingOrderItem(Guid.NewGuid(), scoId, fgItemId, "FG Item", qty: 10m, rate: 50m)
        {
            ReceivedQty = 6m,
        });
        sco.Submit();
        sco.Close();
        sco.Status.ShouldBe(SubcontractingOrderStatus.Closed);

        var scoRepo = Substitute.For<IRepository<SubcontractingOrder, Guid>>();
        scoRepo.GetAsync(scoId).Returns(sco);
        var scrRepo = Substitute.For<IRepository<SubcontractingReceipt, Guid>>();
        var manager = new SubcontractingManager(scoRepo, scrRepo);

        // Normal (non-return) receipt against Closed SCO -> rejected
        var normalReceipt = new SubcontractingReceipt(Guid.NewGuid(), companyId, "SCR-NORM-01", DateTime.UtcNow, supplierId, scoId)
        {
            IsReturn = false,
        };
        normalReceipt.AddItem(new SubcontractingReceiptItem(Guid.NewGuid(), normalReceipt.Id, fgItemId, "FG Item", qty: 2m, rate: 50m));

        var ex = await Should.ThrowAsync<BusinessException>(() => manager.ValidateReceiptAgainstOrderAsync(normalReceipt));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Return receipt against Closed SCO -> allowed, and UpdateStatus keeps SCO Closed
        var returnReceipt = new SubcontractingReceipt(Guid.NewGuid(), companyId, "SCR-RET-01", DateTime.UtcNow, supplierId, scoId)
        {
            IsReturn = true,
        };
        returnReceipt.AddItem(new SubcontractingReceiptItem(Guid.NewGuid(), returnReceipt.Id, fgItemId, "FG Item", qty: -2m, rate: 50m));

        await Should.NotThrowAsync(() => manager.ValidateReceiptAgainstOrderAsync(returnReceipt));
        sco.UpdateStatus();
        sco.Status.ShouldBe(SubcontractingOrderStatus.Closed);
    }

    #endregion

    #region PR #72519 — Name Missing Additional Cost Expense Account Row on Submit

    [Fact]
    public void StockEntryManager_ValidateAdditionalCostExpenseAccounts_NamesMissingRowAndWorkOrderHint_PR72519()
    {
        var validAcct = Guid.NewGuid();

        // Zero amount row without account is ignored; valid row passes
        Should.NotThrow(() => StockEntryManager.ValidateAdditionalCostExpenseAccounts(
            enablePerpetualInventory: true,
            companyName: "Acme Sdn Bhd",
            hasWorkOrder: true,
            additionalCosts: new (int, decimal, Guid?)[] { (1, 0m, null), (2, 150m, validAcct) }));

        // Non-zero row missing account under perpetual inventory -> throws naming row + company default hint
        var ex = Should.Throw<BusinessException>(() => StockEntryManager.ValidateAdditionalCostExpenseAccounts(
            enablePerpetualInventory: true,
            companyName: "Acme Sdn Bhd",
            hasWorkOrder: true,
            additionalCosts: new (int, decimal, Guid?)[] { (1, 100m, validAcct), (2, 75m, null) }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Row 2 of Additional Costs: enter an Expense Account.");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Default Operating Cost Account of Company Acme Sdn Bhd");

        // Perpetual inventory disabled -> skipped
        Should.NotThrow(() => StockEntryManager.ValidateAdditionalCostExpenseAccounts(
            enablePerpetualInventory: false,
            companyName: "Acme Sdn Bhd",
            hasWorkOrder: true,
            additionalCosts: new (int, decimal, Guid?)[] { (1, 75m, null) }));
    }

    #endregion

    #region PR #72554 — Warn on BOM Submit When Operating Cost Has No Default Account

    [Fact]
    public void BillOfMaterials_GetMissingOperatingCostAccountWarning_WarnsOnlyWhenPerpetualAndUnset_PR72554()
    {
        var warning = BillOfMaterials.GetMissingOperatingCostAccountWarning(
            operatingCost: 250m,
            enablePerpetualInventory: true,
            defaultOperatingCostAccountId: null,
            companyName: "Acme Sdn Bhd");

        warning.ShouldNotBeNull();
        warning!.ShouldContain("Acme Sdn Bhd");
        warning.ShouldContain("Default Operating Cost Account");

        BillOfMaterials.GetMissingOperatingCostAccountWarning(
            operatingCost: 250m,
            enablePerpetualInventory: true,
            defaultOperatingCostAccountId: Guid.NewGuid(),
            companyName: "Acme Sdn Bhd").ShouldBeNull();

        BillOfMaterials.GetMissingOperatingCostAccountWarning(
            operatingCost: 0m,
            enablePerpetualInventory: true,
            defaultOperatingCostAccountId: null,
            companyName: "Acme Sdn Bhd").ShouldBeNull();

        BillOfMaterials.GetMissingOperatingCostAccountWarning(
            operatingCost: 250m,
            enablePerpetualInventory: false,
            defaultOperatingCostAccountId: null,
            companyName: "Acme Sdn Bhd").ShouldBeNull();
    }

    #endregion
}
