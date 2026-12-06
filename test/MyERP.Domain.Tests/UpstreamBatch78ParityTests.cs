using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Purchasing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 78:
/// - PurchaseReceiptAppService.ValidateReturnQuantitiesAgainstOriginal enforces cumulative cap
///   across split rows of the same return receipt (ERPNext PR #69324) and sums multi-row original
///   quantities in stock UOM (accepted, rejected, and return-from-rejected-warehouse).
/// - SubcontractingManager.SplitReturnComponentQty skips float-remainder dust using rounded qty
///   while splitting the unrounded qty over order rows without exceeding supplier balances
///   (ERPNext PR #69315).
/// </summary>
public class UpstreamBatch78ParityTests
{
    [Fact]
    public void PurchaseReceipt_SplitReturnRowsSameDocument_EnforcesCumulativeStockCap()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var rejectedWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // Original PR has 2 rows for same item: 6 + 4 = 10 accepted, 3 rejected
        var originalPr = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, warehouseId, "PR-ORIG", today);
        originalPr.AddItem(itemId, "Steel Bar", 6m, 10m, 0m, "Unit", rejectedQty: 2m, rejectedWarehouseId: rejectedWhId);
        originalPr.AddItem(itemId, "Steel Bar", 4m, 10m, 0m, "Unit", rejectedQty: 1m, rejectedWarehouseId: rejectedWhId);

        // Valid split return: -6 and -4 = -10 accepted, -2 and -1 = -3 rejected => exactly within cap
        var validReturn = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, warehouseId, "PR-RET-OK", today)
        {
            IsReturn = true,
            ReturnAgainstId = originalPr.Id,
        };
        validReturn.AddItem(itemId, "Steel Bar", -6m, 10m, 0m, "Unit", rejectedQty: -2m, rejectedWarehouseId: rejectedWhId);
        validReturn.AddItem(itemId, "Steel Bar", -4m, 10m, 0m, "Unit", rejectedQty: -1m, rejectedWarehouseId: rejectedWhId);

        Should.NotThrow(() => PurchaseReceiptAppService.ValidateReturnQuantitiesAgainstOriginal(
            validReturn, originalPr, Array.Empty<PurchaseReceipt>()));

        // Over-return split across 2 rows in same return doc: -7 + -6 = -13 > 10 (each row alone <= 10!)
        var overAcceptedReturn = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, warehouseId, "PR-RET-OVER-ACC", today)
        {
            IsReturn = true,
            ReturnAgainstId = originalPr.Id,
        };
        overAcceptedReturn.AddItem(itemId, "Steel Bar", -7m, 10m, 0m, "Unit");
        overAcceptedReturn.AddItem(itemId, "Steel Bar", -6m, 10m, 0m, "Unit");

        var accEx = Should.Throw<BusinessException>(() =>
            PurchaseReceiptAppService.ValidateReturnQuantitiesAgainstOriginal(
                overAcceptedReturn, originalPr, Array.Empty<PurchaseReceipt>()));
        accEx.Code.ShouldBe(MyERPDomainErrorCodes.ReturnQtyExceedsOriginal);

        // Over-return from rejected warehouse split across 2 rows: -2 + -2 = -4 > 3
        var overRejectedReturn = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, warehouseId, "PR-RET-OVER-REJ", today)
        {
            IsReturn = true,
            ReturnAgainstId = originalPr.Id,
        };
        overRejectedReturn.AddItem(itemId, "Steel Bar", -2m, 10m, 0m, "Unit", returnQtyFromRejectedWarehouse: true);
        overRejectedReturn.AddItem(itemId, "Steel Bar", -2m, 10m, 0m, "Unit", returnQtyFromRejectedWarehouse: true);

        var rejEx = Should.Throw<BusinessException>(() =>
            PurchaseReceiptAppService.ValidateReturnQuantitiesAgainstOriginal(
                overRejectedReturn, originalPr, Array.Empty<PurchaseReceipt>()));
        rejEx.Code.ShouldBe(MyERPDomainErrorCodes.ReturnQtyExceedsOriginal);
    }

    [Fact]
    public void SubcontractingManager_SplitReturnComponentQty_SkipsDustAndSplitsUnroundedQty()
    {
        var row1 = Guid.NewGuid();
        var row2 = Guid.NewGuid();
        var orderRows = new List<(Guid, decimal)>
        {
            (row1, 0.33333m),
            (row2, 0.33333m),
        };

        // Float remainder dust (rounds to 0 at 4 decimals) returns empty
        SubcontractingManager.SplitReturnComponentQty(0.00001m, orderRows, precision: 4)
            .ShouldBeEmpty();

        // Unrounded split across 2 rows never exceeds each row's remaining balance
        // (rounding 0.66666 to 2 decimals = 0.67 would exceed 0.33333 + 0.33333 = 0.66666)
        var split = SubcontractingManager.SplitReturnComponentQty(0.66666m, orderRows, precision: 2);
        split.Count.ShouldBe(2);
        split[0].OrderRowId.ShouldBe(row1);
        split[0].AllocatedQty.ShouldBe(0.33333m);
        split[1].OrderRowId.ShouldBe(row2);
        split[1].AllocatedQty.ShouldBe(0.33333m);
        split.Sum(s => s.AllocatedQty).ShouldBe(0.66666m);
    }
}
