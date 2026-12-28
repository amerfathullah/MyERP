using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting.DomainServices;
using MyERP.Manufacturing;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Subcontracting Receipt — receipt of finished goods from subcontractor.
/// Triggers: SLE for FG stock-in, consumed RM stock-out, cost calculation, GL posting.
/// </summary>
public class SubcontractingReceipt : FullAuditedAggregateRoot<Guid>, IMultiTenant, IAccountableDocument
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string ReceiptNumber { get; set; } = null!;
    public DateTime PostingDate { get; set; }

    public Guid SupplierId { get; set; }
    public Guid SubcontractingOrderId { get; set; }

    public Guid? WarehouseId { get; set; }

    /// <summary>Warehouse where raw materials are held by the subcontractor. Per ERPNext PR #64867 (commit 1bcdf9c96f).</summary>
    public Guid? SupplierWarehouseId { get; set; }

    public decimal NetTotal { get; set; }

    // IAccountableDocument implementation
    public string DocumentType => "SubcontractingReceipt";
    public decimal GrandTotal => NetTotal;
    public decimal TaxAmount => 0;
    public Guid? CustomerId => null;
    Guid? IAccountableDocument.SupplierId => SupplierId;
    public string CurrencyCode { get; set; } = "MYR";
    public decimal ExchangeRate { get; set; } = 1m;

    public SubcontractingReceiptStatus Status { get; private set; } = SubcontractingReceiptStatus.Draft;
    public bool IsReturn { get; set; }
    public Guid? ReturnAgainstReceiptId { get; set; }

    /// <summary>Linked Project (propagated from SCO and enforced per PR #58965).</summary>
    public Guid? ProjectId { get; set; }

    private readonly List<SubcontractingReceiptItem> _items = new();
    public IReadOnlyList<SubcontractingReceiptItem> Items => _items.AsReadOnly();

    protected SubcontractingReceipt() { }

    public SubcontractingReceipt(Guid id, Guid companyId, string receiptNumber, DateTime postingDate,
        Guid supplierId, Guid scoId, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        ReceiptNumber = receiptNumber;
        PostingDate = postingDate;
        SupplierId = supplierId;
        SubcontractingOrderId = scoId;
        TenantId = tenantId;
    }

    public void AddItem(SubcontractingReceiptItem item)
    {
        if (Status != SubcontractingReceiptStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        _items.Add(item);
        NetTotal = _items.Sum(i => i.Amount);
    }

    /// <summary>Recalculates the total after the rows were priced from their actual costs.</summary>
    public void RecalculateNetTotal() => NetTotal = _items.Sum(i => i.Amount);

    public void Submit()
    {
        if (Status != SubcontractingReceiptStatus.Draft || !_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = SubcontractingReceiptStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status == SubcontractingReceiptStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = SubcontractingReceiptStatus.Cancelled;
    }

    /// <summary>
    /// Validates that a return Subcontracting Receipt keeps the original receipt's supplier warehouse.
    /// Per ERPNext PR #65109 (commit d7feab165b).
    /// </summary>
    public void ValidateReturnSupplierWarehouse(Guid? originalSupplierWarehouseId, string originalReceiptNumber)
    {
        if (!IsReturn || !ReturnAgainstReceiptId.HasValue) return;

        if (originalSupplierWarehouseId.HasValue && SupplierWarehouseId != originalSupplierWarehouseId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Supplier Warehouse must be {originalSupplierWarehouseId.Value}, the same as in {originalReceiptNumber}.");
        }
    }

    /// <summary>
    /// Validates that every Secondary Item row on this Subcontracting Receipt references a Finished Good row
    /// that is present on this receipt per ERPNext commits 31d2158574 and 3c355788bb (<c>validate_secondary_items</c>).
    /// </summary>
    public void ValidateSecondaryItemsHaveFinishedGoodRow()
    {
        var fgRowIds = _items
            .Where(i => string.IsNullOrWhiteSpace(i.SecondaryItemType) && !i.ValuationType.HasValue)
            .Select(i => i.Id)
            .ToHashSet();

        for (var idx = 0; idx < _items.Count; idx++)
        {
            var item = _items[idx];
            if (!string.IsNullOrWhiteSpace(item.SecondaryItemType) || item.ValuationType.HasValue)
            {
                if (!item.ReferenceFinishedGoodRowId.HasValue || !fgRowIds.Contains(item.ReferenceFinishedGoodRowId.Value))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Row #{idx + 1}: The Finished Good row of Secondary Item {item.ItemName} is not on this receipt. Remove the Secondary Item row.");
                }
            }
        }
    }

    /// <summary>
    /// Links rebuilt secondary rows of a Subcontracting Receipt return to their rows on the returned
    /// receipt and drops any secondary row that the original receipt did not receive, per
    /// ERPNext PR #70708 (commit 85dafdb5ee, <c>link_returned_secondary_items</c>).
    /// </summary>
    public static List<ReturnSecondaryItemLink> LinkReturnedSecondaryItems(
        IReadOnlyList<ReturnReceiptRowSpec> returnRows,
        IReadOnlyDictionary<Guid, OriginalReceiptRowSpec> originalRows,
        Func<Guid, (decimal BomQuantity, IReadOnlyList<BomSecondaryRowSpec> SecondaryItems)>? getBomSecondaryItems = null)
    {
        if (returnRows == null || returnRows.Count == 0 || originalRows == null || originalRows.Count == 0)
        {
            return new List<ReturnSecondaryItemLink>();
        }

        var secondaryByFgAndBomRow = new Dictionary<(Guid OriginalFgRowId, Guid BomSecondaryItemId), Guid>();
        var legacyByOriginalFgRow = new Dictionary<Guid, List<OriginalReceiptRowSpec>>();

        foreach (var orig in originalRows.Values)
        {
            if (orig.ReferenceFinishedGoodRowId.HasValue && orig.BomSecondaryItemId.HasValue)
            {
                secondaryByFgAndBomRow[(orig.ReferenceFinishedGoodRowId.Value, orig.BomSecondaryItemId.Value)] = orig.RowId;
            }
            else if (orig.ReferenceFinishedGoodRowId.HasValue)
            {
                if (!legacyByOriginalFgRow.TryGetValue(orig.ReferenceFinishedGoodRowId.Value, out var list))
                {
                    list = new List<OriginalReceiptRowSpec>();
                    legacyByOriginalFgRow[orig.ReferenceFinishedGoodRowId.Value] = list;
                }
                list.Add(orig);
            }
        }

        if (getBomSecondaryItems != null)
        {
            foreach (var fgRow in returnRows.Where(r => r.BomId.HasValue && r.OriginalReceiptRowId.HasValue))
            {
                var origFgId = fgRow.OriginalReceiptRowId!.Value;
                if (legacyByOriginalFgRow.TryGetValue(origFgId, out var legacyRows)
                    && originalRows.TryGetValue(origFgId, out var origFg))
                {
                    var (bomQty, bomSecondaries) = getBomSecondaryItems(fgRow.BomId!.Value);
                    var paired = PairLegacySecondaryRows(origFgId, origFg.Qty, bomQty, bomSecondaries, legacyRows);
                    foreach (var kv in paired)
                    {
                        secondaryByFgAndBomRow[kv.Key] = kv.Value;
                    }
                }
            }
        }

        var returnedFgToOrigFg = returnRows
            .Where(r => r.BomId.HasValue && r.OriginalReceiptRowId.HasValue)
            .ToDictionary(r => r.RowId, r => r.OriginalReceiptRowId!.Value);

        var linked = new List<ReturnSecondaryItemLink>();
        foreach (var row in returnRows)
        {
            if (!row.BomSecondaryItemId.HasValue)
            {
                continue;
            }

            if (row.ReferenceFinishedGoodRowId.HasValue
                && returnedFgToOrigFg.TryGetValue(row.ReferenceFinishedGoodRowId.Value, out var origFgId)
                && secondaryByFgAndBomRow.TryGetValue((origFgId, row.BomSecondaryItemId.Value), out var matchedOrigSecId))
            {
                linked.Add(new ReturnSecondaryItemLink(row.RowId, row.BomSecondaryItemId.Value, matchedOrigSecId));
            }
            // Rows with no matching original receipt row are dropped (never received by the original receipt)
        }

        return linked;
    }

    /// <summary>
    /// Pairs legacy receipt secondary rows (without <c>BomSecondaryItemId</c>) with BOM secondary rows
    /// of the same item by choosing the combination of BOM rows whose scaled quantities best match the
    /// received quantities, skipping BOM rows the receipt never received per ERPNext PR #70708.
    /// </summary>
    public static Dictionary<(Guid OriginalFgRowId, Guid BomSecondaryItemId), Guid> PairLegacySecondaryRows(
        Guid originalFgRowId,
        decimal originalFgQty,
        decimal bomQuantity,
        IReadOnlyList<BomSecondaryRowSpec> bomSecondaryItems,
        IReadOnlyList<OriginalReceiptRowSpec> receiptRows)
    {
        var pairs = new Dictionary<(Guid, Guid), Guid>();
        if (receiptRows == null || receiptRows.Count == 0 || bomSecondaryItems == null || bomSecondaryItems.Count == 0)
        {
            return pairs;
        }

        var safeBomQty = bomQuantity > 0m ? bomQuantity : 1m;
        foreach (var itemId in receiptRows.Select(r => r.ItemId).Distinct())
        {
            var byQty = receiptRows.Where(r => r.ItemId == itemId).OrderBy(r => r.Qty).ToList();
            var bomByQty = bomSecondaryItems.Where(b => b.ItemId == itemId).OrderBy(b => b.StockQty).ToList();
            if (bomByQty.Count == 0)
            {
                continue;
            }

            IReadOnlyList<BomSecondaryRowSpec> bestSubset = bomByQty;
            if (byQty.Count <= bomByQty.Count)
            {
                var bestError = decimal.MaxValue;
                foreach (var combo in Combinations(bomByQty, byQty.Count))
                {
                    var error = 0m;
                    for (var i = 0; i < byQty.Count; i++)
                    {
                        error += Math.Abs(originalFgQty * combo[i].StockQty / safeBomQty - byQty[i].Qty);
                    }

                    if (error < bestError)
                    {
                        bestError = error;
                        bestSubset = combo;
                    }
                }
            }

            var count = Math.Min(byQty.Count, bestSubset.Count);
            for (var i = 0; i < count; i++)
            {
                pairs[(originalFgRowId, bestSubset[i].BomSecondaryItemId)] = byQty[i].RowId;
            }
        }

        return pairs;
    }

    private static IEnumerable<List<T>> Combinations<T>(IReadOnlyList<T> source, int k)
    {
        if (k == 0)
        {
            yield return new List<T>();
            yield break;
        }

        if (k > source.Count)
        {
            yield break;
        }

        var indices = Enumerable.Range(0, k).ToArray();
        while (true)
        {
            var combo = new List<T>(k);
            for (var i = 0; i < k; i++)
            {
                combo.Add(source[indices[i]]);
            }
            yield return combo;

            var pos = k - 1;
            while (pos >= 0 && indices[pos] == source.Count - k + pos)
            {
                pos--;
            }

            if (pos < 0)
            {
                yield break;
            }

            indices[pos]++;
            for (var j = pos + 1; j < k; j++)
            {
                indices[j] = indices[j - 1] + 1;
            }
        }
    }

    /// <summary>
    /// Determines whether a newly inserted Subcontracting Receipt should auto-populate secondary items
    /// (co-products/by-products/scrap). Per ERPNext PR #70601 (<c>subcontracting_receipt.py</c>),
    /// receipts inserted directly as submitted (<c>_action == "submit"</c>) must populate secondary
    /// items just like <c>_action == "save"</c>.
    /// </summary>
    public static bool ShouldAutoPopulateSecondaryItemsOnInsert(
        bool isNew,
        string? action,
        bool isTestEnvironment = false)
    {
        if (!isNew || isTestEnvironment || string.IsNullOrWhiteSpace(action))
        {
            return false;
        }

        return string.Equals(action, "save", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action, "submit", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <c>true</c> when secondary items were auto-populated on insert and therefore require
    /// re-running item accounting defaults and item validation afterward (ERPNext PR #70601).
    /// </summary>
    public static bool RequiresPostSecondaryItemDefaultsAndValidation(
        bool isNew,
        string? action,
        int addedSecondaryItemCount,
        bool isTestEnvironment = false)
    {
        return addedSecondaryItemCount > 0
            && ShouldAutoPopulateSecondaryItemsOnInsert(isNew, action, isTestEnvironment);
    }

    /// <summary>
    /// Computes the percentage returned (<c>per_returned</c>) for a Subcontracting Receipt against its
    /// returnable quantity (<c>ReceivedQty - ProcessLossQty</c>) per ERPNext PR #67692
    /// (<c>subcontracting_receipt.py: update_prevdoc_status</c>): a return sends back no process loss,
    /// so returning the full returnable quantity reaches 100% and marks the receipt Returned.
    /// </summary>
    public static decimal CalculatePerReturned(
        IEnumerable<(decimal ReceivedQty, decimal ProcessLossQty, decimal ReturnedQty)>? rows,
        int precision = 4)
    {
        if (rows == null)
        {
            return 0m;
        }

        decimal totalReturnable = 0m;
        decimal totalReturned = 0m;
        foreach (var row in rows)
        {
            var returnable = Math.Max(0m, row.ReceivedQty - row.ProcessLossQty);
            totalReturnable += returnable;
            totalReturned += Math.Max(0m, row.ReturnedQty);
        }

        if (totalReturnable <= 0m)
        {
            return 0m;
        }

        var percentage = Math.Round((totalReturned / totalReturnable) * 100m, precision, MidpointRounding.AwayFromZero);
        return Math.Min(100m, percentage);
    }

    /// <summary>
    /// Returns <c>true</c> once the receipt's returnable quantity (<c>ReceivedQty - ProcessLossQty</c>)
    /// has been completely returned per ERPNext PR #67692.
    /// </summary>
    public static bool IsFullyReturned(
        IEnumerable<(decimal ReceivedQty, decimal ProcessLossQty, decimal ReturnedQty)>? rows,
        int precision = 4) =>
        CalculatePerReturned(rows, precision) >= 100m;

    /// <summary>
    /// Computes the percentage returned across this receipt's finished-good rows (excluding secondary items),
    /// using <see cref="SubcontractingReceiptItem.ReturnableQty"/> (<c>(Qty + RejectedQty) - ProcessLossQty</c>)
    /// per ERPNext PR #67692.
    /// </summary>
    public decimal CalculatePerReturned(int precision = 4)
    {
        var fgRows = _items
            .Where(i => string.IsNullOrWhiteSpace(i.SecondaryItemType) && !i.ValuationType.HasValue)
            .Select(i => (ReceivedQty: i.Qty + i.RejectedQty, i.ProcessLossQty, i.ReturnedQty));
        return CalculatePerReturned(fgRows, precision);
    }

    /// <summary>
    /// Returns <c>true</c> when all finished-good returnable quantity on this receipt has been returned
    /// per ERPNext PR #67692.
    /// </summary>
    public bool IsFullyReturned(int precision = 4) => CalculatePerReturned(precision) >= 100m;

    /// <summary>
    /// Resolves the <c>ServiceCostPerQty</c> for a Subcontracting Receipt return row per ERPNext PR #64197
    /// (commit ff63399b6c, <c>subcontracting_receipt.py: calculate_items_qty_and_amount</c>):
    /// rejected quantity is received without service cost, so returning rejected items books <c>0</c>
    /// service cost while returning accepted items carries the original receipt row's service cost per qty.
    /// </summary>
    public static decimal ResolveReturnRowServiceCostPerQty(
        bool isRejectedReturnRow,
        decimal? originalReceiptRowServiceCostPerQty,
        decimal fallbackServiceCostPerQty = 0m)
    {
        if (!originalReceiptRowServiceCostPerQty.HasValue)
        {
            return isRejectedReturnRow ? 0m : fallbackServiceCostPerQty;
        }

        return isRejectedReturnRow ? 0m : originalReceiptRowServiceCostPerQty.Value;
    }
}

public sealed record ReturnReceiptRowSpec(
    Guid RowId,
    Guid ItemId,
    Guid? BomId,
    Guid? OriginalReceiptRowId,
    Guid? ReferenceFinishedGoodRowId,
    Guid? BomSecondaryItemId);

public sealed record OriginalReceiptRowSpec(
    Guid RowId,
    Guid ItemId,
    decimal Qty,
    Guid? ReferenceFinishedGoodRowId,
    Guid? BomSecondaryItemId);

public sealed record BomSecondaryRowSpec(
    Guid BomSecondaryItemId,
    Guid ItemId,
    decimal StockQty);

public sealed record ReturnSecondaryItemLink(
    Guid ReturnRowId,
    Guid BomSecondaryItemId,
    Guid OriginalReceiptRowId);

public class SubcontractingReceiptItem : Entity<Guid>
{
    public Guid SubcontractingReceiptId { get; set; }
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal Qty { get; set; }
    public decimal RejectedQty { get; set; }
    public decimal ProcessLossQty { get; set; }
    public decimal ReturnedQty { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount => Qty * Rate;

    /// <summary>Raw material cost per received (accepted, rejected and lost) unit.</summary>
    public decimal RmCostPerQty { get; set; }

    /// <summary>Supplier's service cost per received unit, in company currency.</summary>
    public decimal ServiceCostPerQty { get; set; }

    /// <summary>Value of secondary items taken off the finished good, per received unit.</summary>
    public decimal SecondaryItemsCostPerQty { get; set; }

    /// <summary>Qty the row's cost is spread over: accepted, rejected and process loss qty.</summary>
    public decimal CostingQty => Qty + RejectedQty + ProcessLossQty;

    public Guid? WarehouseId { get; set; }
    public Guid? RejectedWarehouseId { get; set; }
    public bool ReturnQtyFromRejectedWarehouse { get; set; }
    public Guid? ExpenseAccountId { get; set; }
    public Guid? ServiceExpenseAccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }

    /// <summary>Finished Good row on this receipt that a Secondary Item row belongs to (ERPNext reference_name, commit 31d2158574).</summary>
    public Guid? ReferenceFinishedGoodRowId { get; set; }

    /// <summary>Returnable quantity excluding process loss (<c>ReceivedQty - ProcessLossQty</c>) per ERPNext commit 17c2629110.</summary>
    public decimal ReturnableQty => Math.Max(0m, (Qty + RejectedQty) - ProcessLossQty);

    /// <summary>
    /// Determines whether a return row with <paramref name="currentReturnReceivedQty"/> (negative) completes the return
    /// of this receipt row's returnable quantity (<c>ReceivedQty - ProcessLossQty</c>) per ERPNext commit 22222b39a8.
    /// </summary>
    public bool IsFinalFinishedGoodReturn(decimal currentReturnReceivedQty, int precision = 4)
    {
        var totalReturned = Math.Round(ReturnedQty - currentReturnReceivedQty, precision, MidpointRounding.AwayFromZero);
        var returnable = Math.Round((Qty + RejectedQty) - ProcessLossQty, precision, MidpointRounding.AwayFromZero);
        return totalReturned >= returnable;
    }

    /// <summary>For secondary items: Co-Product, By-Product, Scrap, Additional Finished Good (PR #59021).</summary>
    public string? SecondaryItemType { get; set; }

    /// <summary>Valuation method for secondary item (PR #59021 / commit bec627c3eb).</summary>
    public SecondaryItemValuationType? ValuationType { get; set; }

    /// <summary>Cost allocation percentage when ValuationType is PercentageOfComponentCost (PR #59021).</summary>
    public decimal? CostAllocationPercentage { get; set; }

    /// <summary>BOM Secondary Item reference when created from a BOM secondary item (PR #59021).</summary>
    public Guid? BomSecondaryItemId { get; set; }

    /// <summary>Batch ID for batch-tracked finished/secondary item (PR #61505).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Guid? BatchId { get; set; }

    protected SubcontractingReceiptItem() { }
    public SubcontractingReceiptItem(Guid id, Guid scrId, Guid itemId, string itemName, decimal qty, decimal rate, Guid? projectId = null)
        : base(id)
    {
        SubcontractingReceiptId = scrId; ItemId = itemId; ItemName = itemName; Qty = qty; Rate = rate; ProjectId = projectId;
    }
}
