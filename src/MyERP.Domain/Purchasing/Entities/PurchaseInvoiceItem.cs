using System;
using MyERP;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Line item in a purchase invoice.
/// Maps to ERPNext accounts/doctype/purchase_invoice_item.
/// </summary>
public class PurchaseInvoiceItem : CreationAuditedEntity<Guid>
{
    public Guid PurchaseInvoiceId { get; set; }
    /// <summary>Zero-based row position within the document (ERPNext idx); the database gives no ordering guarantee.</summary>
    public int Idx { get; set; }
    public Guid ItemId { get; set; }

    public string Description { get; set; } = null!;
    public string Uom { get; set; } = "Unit";
    public decimal Quantity { get; set; }
    /// <summary>Total received quantity. Equals Quantity + RejectedQty.</summary>
    public decimal ReceivedQty { get; set; }
    /// <summary>Rejected quantity (damaged, wrong spec, failed inspection).</summary>
    public decimal RejectedQty { get; set; }
    /// <summary>Warehouse where rejected goods are stored (when UpdateStock=true).</summary>
    public Guid? RejectedWarehouseId { get; set; }
    /// <summary>When true, this item bills the rejected quantity on a stock updating invoice (PR #59258 / commit 16b1be814c).</summary>
    public bool BillsRejectedQuantity { get; set; }
    /// <summary>Quantity billed to supplier: Quantity + RejectedQty when BillsRejectedQuantity is true, else Quantity.</summary>
    public decimal BilledQuantity => (BillsRejectedQuantity && RejectedQty != 0) ? (Quantity + RejectedQty) : Quantity;
    public decimal UnitPrice { get; set; }
    public decimal TaxAmount { get; set; }

    public decimal LineTotal => BilledQuantity * UnitPrice;

    /// <summary>Item's stock UOM. From Item master.</summary>
    public string StockUom { get; set; } = "Unit";

    /// <summary>Conversion factor: transaction UOM → stock UOM.</summary>
    public decimal ConversionFactor { get; set; } = 1m;

    /// <summary>Quantity in stock UOM = Quantity × ConversionFactor.</summary>
    public decimal StockQty => Quantity * ConversionFactor;

    /// <summary>Received quantity in stock UOM = ReceivedQty × ConversionFactor (ERPNext PR #68233 / commit c882ab662d).</summary>
    public decimal ReceivedStockQty => Math.Round(ReceivedQty * ConversionFactor, 4, MidpointRounding.AwayFromZero);

    /// <summary>Rejected quantity in stock UOM = RejectedQty × ConversionFactor.</summary>
    public decimal RejectedStockQty => RejectedQty * ConversionFactor;

    /// <summary>
    /// Combined accepted + rejected quantity in stock UOM rounded once at 4 decimals
    /// per ERPNext PR #66692 (get_stock_qty(row, row.qty + row.rejected_qty)) so
    /// fractional UOM splits leave no residual balance in the in-transit warehouse.
    /// </summary>
    public decimal TotalReceivedStockQty => Math.Round((Quantity + RejectedQty) * ConversionFactor, 4);

    /// <summary>Rate per stock UOM = UnitPrice / ConversionFactor (gotcha #198).</summary>
    public decimal StockUomRate => ConversionFactor > 0 ? Math.Round(UnitPrice / ConversionFactor, 4) : UnitPrice;

    public Guid? TaxCategoryId { get; set; }

    /// <summary>Link to Purchase Order item (for billing qty tracking).</summary>
    public Guid? PurchaseOrderItemId { get; set; }

    /// <summary>Link to Purchase Receipt item (for receipt-to-bill traceability).</summary>
    public Guid? PurchaseReceiptItemId { get; set; }

    /// <summary>Invoice row being returned, on a return invoice (ERPNext purchase_invoice_item).</summary>
    public Guid? PurchaseInvoiceItemId { get; set; }

    /// <summary>
    /// Quantity that needs no further receipt. A row billed from a receipt arrived with it, which ERPNext
    /// records by copying the receipt's qty into received_qty when it makes the invoice.
    /// </summary>
    public decimal ArrivedQty => PurchaseReceiptItemId.HasValue ? Math.Max(ReceivedQty, Quantity) : ReceivedQty;

    /// <summary>Link to Material Request item (for receipt tracking when UpdateStock=true per ERPNext PR #60208 / commit ba48a9d0ad).</summary>
    public Guid? MaterialRequestItemId { get; set; }

    /// <summary>Link to source Sales Invoice item (for inter-company invoiced/return qty tracking, ERPNext PR #66916 / #66937).</summary>
    public Guid? SalesInvoiceItemId { get; set; }

    /// <summary>Source warehouse for internal transfer (when UpdateStock=true).</summary>
    public Guid? FromWarehouseId { get; set; }

    /// <summary>Target warehouse (when UpdateStock=true).</summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>Whether goods are drop-shipped (delivered directly to customer by supplier).</summary>
    public bool DeliveredBySupplier { get; set; }

    /// <summary>LHDN MyInvois self-billed line classification code (001-045; defaults from Item master).</summary>
    public string? ClassificationCode { get; set; }

    /// <summary>Batch ID reference for batch-tracked items on invoice.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Guid? BatchId { get; set; }

    /// <summary>Serial and Batch Bundle ID for serialized/batched tracking.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Guid? SerialAndBatchBundleId { get; set; }

    // --- Deferred Expense fields (mirrors SI deferred revenue) ---
    private bool _enableDeferredExpense;
    /// <summary>When true, expense is recognized over the service period (not at invoice post).</summary>
    public bool EnableDeferredExpense 
    { 
        get => _enableDeferredExpense;
        set 
        {
            _enableDeferredExpense = value;
            if (!value) ClearDeferredFields();
        }
    }

    /// <summary>Deferred expense account (liability account holding pre-paid expense).</summary>
    public Guid? DeferredExpenseAccountId { get; set; }

    /// <summary>Service period start date for deferred expense recognition.</summary>
    public DateTime? ServiceStartDate { get; set; }

    /// <summary>Service period end date for deferred expense recognition.</summary>
    public DateTime? ServiceEndDate { get; set; }

    /// <summary>Service stop date (for early termination of service contracts). Per ERPNext: accounts/deferred_revenue.py.</summary>
    public DateTime? ServiceStopDate { get; set; }

    /// <summary>
    /// Cumulative landed cost voucher amount allocated to this item.
    /// Per ERPNext PR #57475 / #58575: prorated landed cost charge deduction from purchase expense.
    /// </summary>
    public decimal LandedCostVoucherAmount { get; set; }

    /// <summary>
    /// Calculated purchase expense GL amount.
    /// Per PR #57475: deducts landed cost voucher amount to prevent double-counting.
    /// </summary>
    public decimal PurchaseExpenseGlAmount => LineTotal - LandedCostVoucherAmount;

    /// <summary>
    /// Computes purchase expense GL amount after deducting landed cost voucher amount in transaction currency.
    /// Per ERPNext PR #58575 / commit 9cb736a271: prorate landed cost charge into transaction currency.
    /// </summary>
    public decimal GetPurchaseExpenseGlAmount(decimal exchangeRate = 1m)
    {
        var lcvInTxnCurrency = exchangeRate > 0
            ? LandedCostVoucherAmount / exchangeRate
            : LandedCostVoucherAmount;
        return LineTotal - lcvInTxnCurrency;
    }

    /// <summary>
    /// Fills <see cref="ReceivedQty"/> from <c>Quantity + RejectedQty</c> rounded to <paramref name="precision"/>
    /// when <paramref name="updateStock"/> is true, <see cref="ReceivedQty"/> is 0, and either accepted or rejected
    /// qty is non-zero per ERPNext PR #68233 (commits c882ab662d and cf4c5b043b, <c>set_received_qty</c>).
    /// </summary>
    public void SetReceivedQty(bool updateStock = true, int precision = 4)
    {
        if (!updateStock) return;
        if (ReceivedQty == 0m && (Quantity != 0m || RejectedQty != 0m))
        {
            ReceivedQty = Math.Round(Quantity + RejectedQty, precision, MidpointRounding.AwayFromZero);
        }
    }

    /// <summary>
    /// Validates accepted and rejected quantities against received quantity per ERPNext buying_controller (gotchas #488, #3197, PR #68233).
    /// </summary>
    public void ValidateAcceptedRejectedQty(bool isReturn, int precision = 4)
    {
        SetReceivedQty(updateStock: true, precision: precision);

        if (isReturn)
        {
            if (Quantity > 0 || RejectedQty > 0 || ReceivedQty > 0)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Accepted, rejected, and received quantities must be negative for return invoices.");

            if (Math.Abs(Math.Round(ReceivedQty, precision, MidpointRounding.AwayFromZero) - Math.Round(Quantity + RejectedQty, precision, MidpointRounding.AwayFromZero)) > 0.0001m)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Received Qty ({ReceivedQty}) must equal Accepted Qty ({Quantity}) + Rejected Qty ({RejectedQty}).");
        }
        else
        {
            if (Quantity < 0 || RejectedQty < 0 || ReceivedQty < 0)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Accepted, rejected, and received quantities cannot be negative for normal invoices.");

            if (Math.Abs(Math.Round(ReceivedQty, precision, MidpointRounding.AwayFromZero) - Math.Round(Quantity + RejectedQty, precision, MidpointRounding.AwayFromZero)) > 0.0001m)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Received Qty ({ReceivedQty}) must equal Accepted Qty ({Quantity}) + Rejected Qty ({RejectedQty}).");
        }
    }

    protected PurchaseInvoiceItem() { }

    public PurchaseInvoiceItem(
        Guid id, Guid purchaseInvoiceId, Guid itemId,
        string description, decimal quantity, decimal unitPrice, decimal taxAmount, string uom = "Unit",
        Guid? materialRequestItemId = null)
        : base(id)
    {
        PurchaseInvoiceId = purchaseInvoiceId;
        ItemId = itemId;
        Description = description;
        Quantity = quantity;
        UnitPrice = unitPrice;
        TaxAmount = taxAmount;
        Uom = uom;
        MaterialRequestItemId = materialRequestItemId;
    }

    /// <summary>
    /// Clears all deferred expense fields when EnableDeferredExpense is unchecked.
    /// Per ERPNext PR #57140: clear deferred revenue/expense fields on uncheck.
    /// </summary>
    public void ClearDeferredFields()
    {
        _enableDeferredExpense = false;
        DeferredExpenseAccountId = null;
        ServiceStartDate = null;
        ServiceEndDate = null;
        ServiceStopDate = null;
    }
}
