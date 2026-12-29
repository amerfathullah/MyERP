using System;
using Volo.Abp.Domain.Entities.Auditing;

namespace MyERP.Sales.Entities;

/// <summary>
/// Line item in a sales invoice.
/// Maps to ERPNext accounts/doctype/sales_invoice_item.
/// </summary>
public class SalesInvoiceItem : CreationAuditedEntity<Guid>
{
    public Guid SalesInvoiceId { get; set; }
    /// <summary>Zero-based row position within the document (ERPNext idx); the database gives no ordering guarantee.</summary>
    public int Idx { get; set; }
    public Guid ItemId { get; set; }

    public string Description { get; set; } = null!;
    public string Uom { get; set; } = "Unit";
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal TaxAmount { get; set; }

    /// <summary>Quantity * UnitPrice (before tax).</summary>
    public decimal LineTotal => Quantity * UnitPrice;

    /// <summary>LineTotal + TaxAmount.</summary>
    public decimal LineTotalWithTax => LineTotal + TaxAmount;

    /// <summary>Item's stock UOM. From Item master.</summary>
    public string StockUom { get; set; } = "Unit";

    /// <summary>Conversion factor: transaction UOM → stock UOM.</summary>
    public decimal ConversionFactor { get; set; } = 1m;

    /// <summary>Quantity in stock UOM = Quantity × ConversionFactor.</summary>
    public decimal StockQty => Quantity * ConversionFactor;

    /// <summary>Rate per stock UOM = UnitPrice / ConversionFactor (gotcha #198).</summary>
    public decimal StockUomRate => ConversionFactor > 0 ? Math.Round(UnitPrice / ConversionFactor, 4) : UnitPrice;

    /// <summary>Tax category used for this line item.</summary>
    public Guid? TaxCategoryId { get; set; }

    /// <summary>Link to Sales Order item (for billing qty tracking).</summary>
    public Guid? SalesOrderItemId { get; set; }

    // Deferred Revenue fields
    private bool _enableDeferredRevenue;
    /// <summary>Enable deferred revenue recognition for this line item.</summary>
    public bool EnableDeferredRevenue 
    { 
        get => _enableDeferredRevenue;
        set 
        {
            _enableDeferredRevenue = value;
            if (!value) ClearDeferredFields();
        }
    }

    /// <summary>Account to post deferred revenue (liability until recognized).</summary>
    public Guid? DeferredRevenueAccountId { get; set; }

    /// <summary>Service period start date (for proration).</summary>
    public DateTime? ServiceStartDate { get; set; }

    /// <summary>Service period end date.</summary>
    public DateTime? ServiceEndDate { get; set; }

    /// <summary>Service stop date (for early contract termination). Per ERPNext: accounts/deferred_revenue.py.</summary>
    public DateTime? ServiceStopDate { get; set; }

    // Valuation fields (for gross profit)
    /// <summary>Cost rate at time of billing (from stock valuation or last purchase rate).</summary>
    public decimal ValuationRate { get; set; }

    /// <summary>Gross profit per stock unit: (StockUomRate - ValuationRate) * StockQty (per ERPNext selling_controller.py / PR #63122).</summary>
    public decimal GrossProfit => (StockUomRate - ValuationRate) * StockQty;

    /// <summary>Link to Delivery Note item (for DN billing status tracking, per ERPNext dn_detail).</summary>
    public Guid? DeliveryNoteItemId { get; set; }

    /// <summary>Link to source Purchase Invoice item (for inter-company invoiced qty tracking).</summary>
    public Guid? PurchaseInvoiceItemId { get; set; }

    /// <summary>Whether this line item represents a fixed asset sale.</summary>
    public bool IsFixedAsset { get; set; }

    /// <summary>Linked fixed asset ID for asset disposal/sale.</summary>
    public Guid? AssetId { get; set; }

    /// <summary>
    /// Gross value of the asset when the invoice was submitted, in company currency. Stored so that posting
    /// and later reposts are not affected by changes to the asset (ERPNext asset_gross_value).
    /// </summary>
    public decimal? AssetGrossValue { get; set; }

    /// <summary>Book value of the asset on the day of sale (ERPNext asset_value_after_depreciation).</summary>
    public decimal? AssetValueAfterDepreciation { get; set; }

    /// <summary>LHDN MyInvois line classification code (001-045; defaults from Item master).</summary>
    public string? ClassificationCode { get; set; }

    /// <summary>Batch ID reference for batch-tracked items on invoice.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Guid? BatchId { get; set; }

    /// <summary>Serial number reference for serialized items on invoice.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Guid? SerialNoId { get; set; }

    /// <summary>Comma-separated or single serial number string.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? SerialNo { get; set; }

    /// <summary>Serial and Batch Bundle ID for serialized/batched tracking.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Guid? SerialAndBatchBundleId { get; set; }

    /// <summary>Product Bundle version ID for bundle items.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Guid? ProductBundleId { get; set; }

    /// <summary>
    /// Clears all deferred revenue fields when the user unchecks EnableDeferredRevenue.
    /// Per PR #57140: prevents orphaned account/date fields when deferred is disabled.
    /// </summary>
    public void ClearDeferredRevenueFields()
    {
        _enableDeferredRevenue = false;
        DeferredRevenueAccountId = null;
        ServiceStartDate = null;
        ServiceEndDate = null;
        ServiceStopDate = null;
    }

    protected SalesInvoiceItem() { }

    public SalesInvoiceItem(
        Guid id,
        Guid salesInvoiceId,
        Guid itemId,
        string description,
        decimal quantity,
        decimal unitPrice,
        decimal taxAmount,
        string uom = "Unit") : base(id)
    {
        SalesInvoiceId = salesInvoiceId;
        ItemId = itemId;
        Description = description;
        Quantity = quantity;
        UnitPrice = unitPrice;
        TaxAmount = taxAmount;
        Uom = uom;
    }

    /// <summary>
    /// Clears all deferred revenue fields when EnableDeferredRevenue is unchecked.
    /// Per ERPNext PR #57140: clear deferred revenue/expense fields on uncheck.
    /// </summary>
    public void ClearDeferredFields()
    {
        _enableDeferredRevenue = false;
        DeferredRevenueAccountId = null;
        ServiceStartDate = null;
        ServiceEndDate = null;
        ServiceStopDate = null;
    }
}
