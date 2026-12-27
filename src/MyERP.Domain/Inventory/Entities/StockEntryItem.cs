using System;
using MyERP.Manufacturing;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Individual item line in a stock entry.
/// </summary>
public class StockEntryItem : CreationAuditedEntity<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid StockEntryId { get; set; }
    public Guid ItemId { get; set; }
    public decimal Quantity { get; set; }

    /// <summary>Source warehouse (for issue/transfer).</summary>
    public Guid? SourceWarehouseId { get; set; }

    /// <summary>Target warehouse (for receipt/transfer).</summary>
    public Guid? TargetWarehouseId { get; set; }

    /// <summary>Cost per stock UOM unit at time of transaction (ERPNext basic_rate).</summary>
    public decimal? ValuationRate { get; set; }

    /// <summary>Batch this movement is against, for batch-tracked items.</summary>
    public Guid? BatchId { get; set; }

    /// <summary>Marks this item as the finished good in Manufacture/Repack entries.</summary>
    public bool IsFinishedItem { get; set; }

    /// <summary>When true, user must manually enter the valuation rate (multi-FG Repack).</summary>
    public bool SetBasicRateManually { get; set; }

    /// <summary>When true, this finished good row takes zero valuation rate and no share of consumed cost (PR #59881).</summary>
    public bool AllowZeroValuationRate { get; set; }

    /// <summary>For secondary items: CoProduct, ByProduct, Scrap.</summary>
    public string? SecondaryItemType { get; set; }

    /// <summary>Valuation method for secondary item (PR #59021 / commit bec627c3eb).</summary>
    public SecondaryItemValuationType? ValuationType { get; set; }

    /// <summary>BOM Secondary Item reference when created from a BOM secondary item (PR #59021).</summary>
    public Guid? BomSecondaryItemId { get; set; }

    /// <summary>Per-item process loss percentage for secondary items.</summary>
    public decimal ProcessLossPercentage { get; set; }

    /// <summary>Link to source stock entry detail row (for Disassemble scale factor matching).</summary>
    public Guid? SourceStockEntryDetailId { get; set; }

    /// <summary>Material Request line this item was pulled from, for fulfillment tracking (Transfer/Issue MR types).</summary>
    public Guid? MaterialRequestItemId { get; set; }

    /// <summary>
    /// Original BOM / Work Order item ID when this row substitutes an alternative item.
    /// Maps to ERPNext stock/doctype/stock_entry_detail/stock_entry_detail.json (original_item) / PR #60130.
    /// </summary>
    public Guid? OriginalItemId { get; set; }

    /// <summary>
    /// Indicates whether alternative item substitution is allowed on this line (PR #60090).
    /// </summary>
    public bool AllowAlternativeItem { get; set; }

    /// <summary>Cost center for this line item (falls back to parent StockEntry.CostCenterId).</summary>
    public Guid? CostCenterId { get; set; }

    /// <summary>Expense account for this line item (e.g., Difference Account on repack/manufacture).</summary>
    public Guid? ExpenseAccountId { get; set; }

    /// <summary>Project for this line item (falls back to parent StockEntry.ProjectId, PR #51014 / commit e57d2b4811).</summary>
    public Guid? ProjectId { get; set; }

    /// <summary>UOM of <see cref="Quantity"/>. Null on rows older than the column: read as the stock UOM.</summary>
    public string? Uom { get; set; }

    /// <summary>Stock UOM from Item master.</summary>
    public string StockUom { get; set; } = "Unit";

    /// <summary>Conversion factor: transaction UOM → stock UOM.</summary>
    public decimal ConversionFactor { get; set; } = 1m;

    /// <summary>Quantity in stock UOM (per PR #57710: disassembly aggregates in stock UOM).</summary>
    public decimal StockQty => Math.Round(Quantity * (ConversionFactor > 0m ? ConversionFactor : 1m), 4);

    /// <summary>Additional costs distributed onto this incoming item line (per ERPNext commit 074c84e880 / PR #58433).</summary>
    public decimal AdditionalCost { get; set; }

    /// <summary>
    /// Basic amount of line item (StockQty * ValuationRate; the rate is per stock UOM).
    /// Recalculates when quantity changes per ERPNext PR #60751 / commit 44b0443ef8.
    /// </summary>
    public decimal BasicAmount => StockQty * (ValuationRate ?? 0m);

    /// <summary>
    /// Total amount of line item including distributed additional costs.
    /// Recalculates when quantity changes per ERPNext PR #60751 / commit 44b0443ef8.
    /// </summary>
    public decimal Amount => BasicAmount + AdditionalCost;

    protected StockEntryItem() { }

    public StockEntryItem(Guid id, Guid stockEntryId, Guid itemId, decimal quantity,
        Guid? sourceWarehouseId, Guid? targetWarehouseId, decimal? valuationRate = null)
        : base(id)
    {
        StockEntryId = stockEntryId;
        ItemId = itemId;
        Quantity = quantity;
        SourceWarehouseId = sourceWarehouseId;
        TargetWarehouseId = targetWarehouseId;
        ValuationRate = valuationRate;
    }
}
