using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch302ParityTests
{
    #region PR #65949 — Evaluate Inventory Dimension conditions on plain field values

    [Fact]
    public void BuildConditionEvaluationContext_StripsVirtualAndDelegateFieldsAndSetsDoctype()
    {
        var docFields = new Dictionary<string, object?>
        {
            ["item_code"] = "ITEM-001",
            ["qty"] = 5m,
            ["virtual_note"] = "should-be-excluded",
            ["db_insert"] = new Action(() => { }),
        };
        var parentFields = new Dictionary<string, object?>
        {
            ["purpose"] = "Material Issue",
            ["computed_virtual"] = 99,
        };

        var context = InventoryDimensionValidationService.BuildConditionEvaluationContext(
            documentType: "Stock Entry Detail",
            docFieldValues: docFields,
            parentDocumentType: "Stock Entry",
            parentFieldValues: parentFields,
            docVirtualFields: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "virtual_note" },
            parentVirtualFields: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "computed_virtual" });

        context.Doc["doctype"].ShouldBe("Stock Entry Detail");
        context.Doc["item_code"].ShouldBe("ITEM-001");
        context.Doc["qty"].ShouldBe(5m);
        context.Doc.ContainsKey("virtual_note").ShouldBeFalse();
        context.Doc.ContainsKey("db_insert").ShouldBeFalse();

        context.Parent.ShouldNotBeNull();
        context.Parent!["doctype"].ShouldBe("Stock Entry");
        context.Parent["purpose"].ShouldBe("Material Issue");
        context.Parent.ContainsKey("computed_virtual").ShouldBeFalse();

        var dims = new[]
        {
            new InventoryDimensionDefinition("Rack", "rack", "Stock Entry", false, false, "parent.purpose == 'Material Issue'"),
            new InventoryDimensionDefinition("Shelf", "shelf", "Stock Entry", false, false, "parent.purpose == 'Material Receipt'"),
        };

        var matched = InventoryDimensionValidationService.EvaluateInventoryDimensionsOnFieldValues(
            dims,
            context,
            (cond, ctx) => cond.Contains("'Material Issue'", StringComparison.Ordinal)
                && Equals(ctx.Parent?["purpose"], "Material Issue"));

        matched.Count.ShouldBe(1);
        matched[0].DimensionName.ShouldBe("Rack");
    }

    #endregion

    #region PR #65267 — Carry RFQ row accounting dimensions into Supplier Quotation items

    [Fact]
    public void MapSupplierQuotationItemFromRfqRow_CopiesAccountingDimensionsAndRejectsForeignRow()
    {
        var rowId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var mrItemId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var ccId = Guid.NewGuid();

        var rfqRows = new Dictionary<Guid, RfqRowForSupplierQuotation>
        {
            [rowId] = new RfqRowForSupplierQuotation(
                RowId: rowId,
                ItemId: itemId,
                Description: "Steel Rod",
                Uom: "Kg",
                WarehouseId: whId,
                MaterialRequestItemId: mrItemId,
                ProjectId: projectId,
                CostCenterId: ccId,
                AccountingDimensions: new Dictionary<string, string?>
                {
                    ["branch"] = "KL-HQ",
                    ["department"] = "Operations",
                    ["unregistered_field"] = "ignore-me",
                }),
        };

        var mapped = RequestForQuotation.MapSupplierQuotationItemFromRfqRow(
            rfqRows,
            rowId,
            supplierQty: 25m,
            supplierRate: 12.34567m,
            accountingDimensionFields: new[] { "branch", "department" },
            rfqNumber: "RFQ-0001",
            rowIndex: 1,
            ratePrecision: 4);

        mapped.ItemId.ShouldBe(itemId);
        mapped.Uom.ShouldBe("Kg");
        mapped.WarehouseId.ShouldBe(whId);
        mapped.MaterialRequestItemId.ShouldBe(mrItemId);
        mapped.ProjectId.ShouldBe(projectId);
        mapped.CostCenterId.ShouldBe(ccId);
        mapped.Qty.ShouldBe(25m);
        mapped.Rate.ShouldBe(12.3457m);
        mapped.AccountingDimensions.Count.ShouldBe(2);
        mapped.AccountingDimensions["branch"].ShouldBe("KL-HQ");
        mapped.AccountingDimensions["department"].ShouldBe("Operations");
        mapped.AccountingDimensions.ContainsKey("unregistered_field").ShouldBeFalse();

        // Unknown row ID must be rejected
        var ex = Should.Throw<BusinessException>(() =>
            RequestForQuotation.MapSupplierQuotationItemFromRfqRow(
                rfqRows,
                Guid.NewGuid(),
                supplierQty: 1m,
                supplierRate: 10m,
                accountingDimensionFields: new[] { "branch" },
                rfqNumber: "RFQ-0001",
                rowIndex: 2));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("RFQ-0001");
    }

    #endregion

    #region PR #65951 — Sanitize Request for Quotation email preview HTML

    [Fact]
    public void SanitizeEmailPreviewHtml_StripsScriptsEventHandlersAndJavascriptUrls()
    {
        var unsafeHtml =
            "<p>Please quote <strong onclick=\"alert(1)\">Steel Rod</strong></p>" +
            "<script>fetch('https://evil.example')</script>" +
            "<iframe src=\"https://evil.example/frame\"></iframe>" +
            "<a href=\"javascript:alert(2)\">View RFQ</a>" +
            "<img src=\"x\" onerror=alert(3)>";

        var clean = RequestForQuotation.SanitizeEmailPreviewHtml(unsafeHtml);

        clean.ShouldContain("<p>Please quote <strong");
        clean.ShouldContain("Steel Rod</strong></p>");
        clean.ShouldNotContain("<script");
        clean.ShouldNotContain("fetch(");
        clean.ShouldNotContain("<iframe");
        clean.ShouldNotContain("onclick");
        clean.ShouldNotContain("onerror");
        clean.ShouldNotContain("javascript:");
    }

    #endregion

    #region PR #70060 — Batch Stock Reconciliation Item lookups in Stock Balance

    [Fact]
    public void BuildSingleEntryStockReconciliationQtyMap_BatchesSingleEntryIdsInOneCall()
    {
        var singleNonZero = Guid.NewGuid();
        var singleZeroQty = Guid.NewGuid();
        var multiEntry = Guid.NewGuid();
        var fetchCalls = 0;
        IReadOnlyCollection<Guid>? requestedIds = null;

        var map = BinService.BuildSingleEntryStockReconciliationQtyMap(
            sleCountsByVoucherDetail: new[]
            {
                (singleNonZero, 1),
                (singleZeroQty, 1),
                (multiEntry, 2),
            },
            batchFetchReconciliationItems: ids =>
            {
                fetchCalls++;
                requestedIds = ids;
                return new[]
                {
                    (singleNonZero, Qty: 10m, CurrentQty: 4m),
                    (singleZeroQty, Qty: 0m, CurrentQty: 5m),
                };
            });

        fetchCalls.ShouldBe(1);
        requestedIds.ShouldNotBeNull();
        requestedIds!.Count.ShouldBe(2);
        requestedIds.ShouldContain(singleNonZero);
        requestedIds.ShouldContain(singleZeroQty);
        requestedIds.ShouldNotContain(multiEntry);

        map.Count.ShouldBe(1);
        map[singleNonZero].ShouldBe(4m);
        map.ContainsKey(singleZeroQty).ShouldBeFalse();

        // When no single-entry rows exist, batch fetcher is not invoked at all
        var emptyCalls = 0;
        var emptyMap = BinService.BuildSingleEntryStockReconciliationQtyMap(
            new[] { (multiEntry, 3) },
            _ => { emptyCalls++; return Array.Empty<(Guid, decimal, decimal)>(); });
        emptyCalls.ShouldBe(0);
        emptyMap.ShouldBeEmpty();
    }

    #endregion
}
