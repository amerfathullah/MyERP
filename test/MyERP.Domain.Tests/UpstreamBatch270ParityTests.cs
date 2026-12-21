using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 270 upstream ERPNext fixes:
/// - PR #67693 (stock/doctype/item/item.py): block removing an Item UOM still referenced by an Item Price
/// - PR #67435 (controllers/buying_controller.py): stop at the first default supplier found from item defaults
/// - PR #67408 (buying/report/subcontract_order_summary/subcontract_order_summary.py): include Subcontracting Order rows without supplied raw materials
/// - PR #67401 (controllers/subcontracting_controller.py): cumulative-weight rounded distribution of Subcontracting additional costs
/// </summary>
public class UpstreamBatch270ParityTests
{
    #region PR #67693 — Block Removing Item UOM Used by Item Price

    [Fact]
    public void Item_ValidateRemovedUomsNotInItemPrice_ThrowsWhenRemovedUomUsedByPrice_PR67693()
    {
        var pricesByUom = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Box"] = "PRICE-001",
        };

        // Keeping "Box" passes
        Should.NotThrow(() => Item.ValidateRemovedUomsNotInItemPrice(
            previousUoms: new[] { "Nos", "Box", "Carton" },
            currentUoms: new[] { "Nos", "Box" },
            itemPriceNameByUom: pricesByUom));

        // Removing "Box" throws ValidationFailed referencing UOM and Item Price
        var ex = Should.Throw<BusinessException>(() => Item.ValidateRemovedUomsNotInItemPrice(
            previousUoms: new[] { "Nos", "Box" },
            currentUoms: new[] { "Nos" },
            itemPriceNameByUom: pricesByUom));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Box");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("PRICE-001");
    }

    #endregion

    #region PR #67435 — Stop at First Default Supplier Found From Item Defaults

    [Fact]
    public void PurchaseOrder_ResolveDefaultSupplierFromItemDefaults_StopsAtFirstNonEmptySupplier_PR67435()
    {
        var supplierA = Guid.NewGuid();
        var supplierB = Guid.NewGuid();
        var groupSupplierC = Guid.NewGuid();

        // First row has item default supplier -> breaks immediately, does NOT overwrite with row 2
        PurchaseOrderManager.ResolveDefaultSupplierFromItemDefaults(new (Guid?, Guid?)[]
        {
            (supplierA, groupSupplierC),
            (supplierB, null),
        }).ShouldBe(supplierA);

        // First row has no item default, falls back to its item group default and stops before row 2
        PurchaseOrderManager.ResolveDefaultSupplierFromItemDefaults(new (Guid?, Guid?)[]
        {
            (null, groupSupplierC),
            (supplierB, null),
        }).ShouldBe(groupSupplierC);

        // Skips empty first row and resolves second row
        PurchaseOrderManager.ResolveDefaultSupplierFromItemDefaults(new (Guid?, Guid?)[]
        {
            (null, null),
            (supplierB, null),
        }).ShouldBe(supplierB);
    }

    #endregion

    #region PR #67408 — Include Subcontracting Order Row Without Supplied Materials

    [Fact]
    public void Subcontracting_BuildSubcontractOrderSummaryRows_IncludesOrderWithNoSuppliedMaterials_PR67408()
    {
        var rows = SubcontractingManager.BuildSubcontractOrderSummaryRows<string, string>(new (string, IReadOnlyList<string>?)[]
        {
            ("SCO-001/FG-1", Array.Empty<string>()),
            ("SCO-002/FG-2", new[] { "RM-A", "RM-B" }),
        });

        rows.Count.ShouldBe(3);
        rows[0].OrderItem.ShouldBe("SCO-001/FG-1");
        rows[0].SuppliedItem.ShouldBeNull();
        rows[0].IsFirstRowForOrderItem.ShouldBeTrue();

        rows[1].OrderItem.ShouldBe("SCO-002/FG-2");
        rows[1].SuppliedItem.ShouldBe("RM-A");
        rows[1].IsFirstRowForOrderItem.ShouldBeTrue();

        rows[2].OrderItem.ShouldBe("SCO-002/FG-2");
        rows[2].SuppliedItem.ShouldBe("RM-B");
        rows[2].IsFirstRowForOrderItem.ShouldBeFalse();
    }

    #endregion

    #region PR #67401 — Cumulative-Weight Rounded Distribution of Subcontracting Additional Costs

    [Fact]
    public void Subcontracting_CalculateAdditionalCostPerQty_RoundsSharesToExactTotalAndRejectsZeroWeight_PR67401()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var r3 = Guid.NewGuid();
        var secondary = Guid.NewGuid();

        // 100.00 split equally across 3 rows of qty 1 -> 33.33 + 33.34 + 33.33 = 100.00 exact, secondary excluded
        var result = SubcontractingManager.CalculateAdditionalCostPerQty(
            totalAdditionalCosts: 100m,
            distributeBasedOn: "Qty",
            rows: new[]
            {
                new SubcontractingAdditionalCostRow(r1, Amount: 100m, CostingQty: 1m),
                new SubcontractingAdditionalCostRow(r2, Amount: 100m, CostingQty: 1m),
                new SubcontractingAdditionalCostRow(r3, Amount: 100m, CostingQty: 1m),
                new SubcontractingAdditionalCostRow(secondary, Amount: 50m, CostingQty: 1m, IsSecondaryItem: true),
            },
            precision: 2);

        result.ContainsKey(secondary).ShouldBeFalse();
        result.Values.Sum(v => v.Share).ShouldBe(100m);
        result.Values.All(v => v.Share >= 0m).ShouldBeTrue();

        // Zero total weight throws ValidationFailed
        Should.Throw<BusinessException>(() => SubcontractingManager.CalculateAdditionalCostPerQty(
            totalAdditionalCosts: 50m,
            distributeBasedOn: "Amount",
            rows: new[]
            {
                new SubcontractingAdditionalCostRow(r1, Amount: 0m, CostingQty: 5m),
            }))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Zero additional costs zeroes every FG row without throwing even if amounts are 0
        var zeroResult = SubcontractingManager.CalculateAdditionalCostPerQty(
            totalAdditionalCosts: 0m,
            distributeBasedOn: "Amount",
            rows: new[] { new SubcontractingAdditionalCostRow(r1, Amount: 0m, CostingQty: 5m) });
        zeroResult[r1].ShouldBe((0m, 0m));
    }

    #endregion
}
