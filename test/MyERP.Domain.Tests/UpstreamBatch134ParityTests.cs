using System;
using System.Collections.Generic;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch134ParityTests
{
    [Fact]
    public void ValidateNewItemTypes_BlocksNonSalesOnSellingAndNonPurchaseOnBuyingButSkipsExistingRows()
    {
        var existingRowId = Guid.NewGuid();

        // Existing rows are exempt even if item flag later changed
        Should.NotThrow(() => ChildItemUpdateService.ValidateNewItemTypes(
            "Sales Order",
            new[]
            {
                new UpdateItemRowTypeInput(existingRowId, "LEGACY-ITEM", IsSalesItem: false, IsPurchaseItem: true),
                new UpdateItemRowTypeInput(null, "SELL-ITEM", IsSalesItem: true, IsPurchaseItem: false),
            }));

        var salesEx = Should.Throw<BusinessException>(() => ChildItemUpdateService.ValidateNewItemTypes(
            "Sales Order",
            new[]
            {
                new UpdateItemRowTypeInput(null, "BUY-ONLY", IsSalesItem: false, IsPurchaseItem: true),
            }));
        (salesEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("BUY-ONLY");
        (salesEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("sales item");

        var purchaseEx = Should.Throw<BusinessException>(() => ChildItemUpdateService.ValidateNewItemTypes(
            "Purchase Order",
            new[]
            {
                new UpdateItemRowTypeInput(null, "SELL-ONLY", IsSalesItem: true, IsPurchaseItem: false),
            }));
        (purchaseEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("SELL-ONLY");
        (purchaseEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("purchase item");
    }

    [Fact]
    public void ItemRestrictedStockFields_BlocksChangingCustomerProvidedFlagAfterStockTransactions()
    {
        var before = new ItemRestrictedFieldSnapshot(
            MaintainStock: true,
            HasSerialNo: false,
            HasBatchNo: false,
            IsCustomerProvidedItem: false,
            ValuationMethod: ValuationMethod.FIFO);
        var after = before with { IsCustomerProvidedItem = true };

        // Allowed when no stock transactions exist
        Should.NotThrow(() => Item.ValidateRestrictedStockFieldsOnExistingTransactions(
            "ITEM-001", hasStockTransactions: false, before, after));

        // Blocked once stock transactions exist
        var ex = Should.Throw<BusinessException>(() => Item.ValidateRestrictedStockFieldsOnExistingTransactions(
            "ITEM-001", hasStockTransactions: true, before, after));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Is Customer Provided Item");
    }

    [Fact]
    public void WarehouseValidateCustomerChange_BlocksChangingCustomerWhenStockTransactionsExist()
    {
        var wh = new Warehouse(Guid.NewGuid(), Guid.NewGuid(), "Cust Warehouse");
        var cust1 = Guid.NewGuid();
        var cust2 = Guid.NewGuid();

        // Allowed on insert, unchanged customer, no prior customer, or no SLEs
        Should.NotThrow(() => wh.ValidateCustomerChange(isNew: true, cust1, cust2, hasNonCancelledStockLedgerEntries: true));
        Should.NotThrow(() => wh.ValidateCustomerChange(isNew: false, cust1, cust1, hasNonCancelledStockLedgerEntries: true));
        Should.NotThrow(() => wh.ValidateCustomerChange(isNew: false, null, cust2, hasNonCancelledStockLedgerEntries: true));
        Should.NotThrow(() => wh.ValidateCustomerChange(isNew: false, cust1, cust2, hasNonCancelledStockLedgerEntries: false));

        var ex = Should.Throw<BusinessException>(() =>
            wh.ValidateCustomerChange(isNew: false, cust1, cust2, hasNonCancelledStockLedgerEntries: true));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Cust Warehouse");
    }

    [Fact]
    public void MaterialRequestRecalculateItemAmounts_RecomputesQtyTimesRate()
    {
        var mr = new MaterialRequest(Guid.NewGuid(), Guid.NewGuid(), "MR-001", MaterialRequestType.Purchase, DateTime.UtcNow);
        mr.AddItem(Guid.NewGuid(), "Bolt", 5m, "Nos", rate: 10m);
        mr.Items[0].Amount.ShouldBe(50m);

        mr.Items[0].Quantity = 3m;
        mr.Items[0].Rate = 12.345m;
        mr.RecalculateItemAmounts();

        mr.Items[0].Amount.ShouldBe(37.04m);
    }

    [Fact]
    public void PurchaseReceiptDebitNoteBilling_LowersAmountWithoutReducingBilledQtyUnlessReturnUnbilled()
    {
        var prItemId = Guid.NewGuid();
        var piItemId = Guid.NewGuid();

        PurchaseReceiptManager.IsInvoiceDebitNote(isReturn: true, updateStock: false, purchaseInvoiceItemId: piItemId)
            .ShouldBeTrue();
        PurchaseReceiptManager.IsInvoiceDebitNote(isReturn: true, updateStock: true, purchaseInvoiceItemId: piItemId)
            .ShouldBeFalse();
        PurchaseReceiptManager.IsInvoiceDebitNote(isReturn: true, updateStock: false, purchaseInvoiceItemId: null)
            .ShouldBeFalse();

        // Case 1: Rate-only debit note (no returned receipt) lowers amount 1000 -> 800, keeps billed qty at 10
        var rateOnlyRows = new[]
        {
            new PurchaseInvoiceReceiptRowSnapshot(prItemId, BaseNetAmount: 1000m, Qty: 10m, IsReturn: false, UpdateStock: false, PurchaseInvoiceItemId: null),
            new PurchaseInvoiceReceiptRowSnapshot(prItemId, BaseNetAmount: -200m, Qty: -10m, IsReturn: true, UpdateStock: false, PurchaseInvoiceItemId: piItemId),
        };
        var rateOnlyResult = PurchaseReceiptManager.ComputeBilledQtyAndAmountForPurchaseReceiptRows(rateOnlyRows);
        rateOnlyResult[prItemId].Amount.ShouldBe(800m);
        rateOnlyResult[prItemId].Qty.ShouldBe(10m);

        // Case 2: 4 units returned on return receipt (1 already billed on return -> 3 left); debit note qty 10 reduces billed qty by min(10, 3) = 3
        var returnedLeft = PurchaseReceiptManager.ComputeReturnedQtyLeftForInvoiceDebitNotes(
            new Dictionary<Guid, decimal> { [prItemId] = 4m },
            new Dictionary<Guid, decimal> { [prItemId] = 1m });
        returnedLeft[prItemId].ShouldBe(3m);

        var withReturnResult = PurchaseReceiptManager.ComputeBilledQtyAndAmountForPurchaseReceiptRows(rateOnlyRows, returnedLeft);
        withReturnResult[prItemId].Amount.ShouldBe(800m);
        withReturnResult[prItemId].Qty.ShouldBe(7m);
    }
}
