using System;
using Volo.Abp.Domain.Entities.Auditing;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Line item in a purchase receipt.
/// Maps to ERPNext stock/doctype/purchase_receipt_item.
/// </summary>
public class PurchaseReceiptItem : CreationAuditedEntity<Guid>
{
    public Guid PurchaseReceiptId { get; set; }
    /// <summary>Zero-based row position within the document (ERPNext idx); the database gives no ordering guarantee.</summary>
    public int Idx { get; set; }
    public Guid ItemId { get; set; }

    public string Description { get; set; } = null!;
    public string Uom { get; set; } = "Unit";
    public decimal Quantity { get; set; }
    public decimal ReceivedQty { get; set; }
    public decimal RejectedQty { get; set; }
    public Guid? RejectedWarehouseId { get; set; }
    /// <summary>Per ERPNext PR #60672 / commit 4cc2ffb2a8: marks whether return row returns from rejected warehouse.</summary>
    public bool ReturnQtyFromRejectedWarehouse { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal TaxAmount { get; set; }

    public decimal LineTotal => Quantity * UnitPrice;

    /// <summary>Item's stock UOM. From Item master.</summary>
    public string StockUom { get; set; } = "Unit";

    /// <summary>Conversion factor: transaction UOM → stock UOM.</summary>
    public decimal ConversionFactor { get; set; } = 1m;

    /// <summary>Quantity in stock UOM = Quantity × ConversionFactor. Used for SLE creation.</summary>
    public decimal StockQty => Quantity * ConversionFactor;

    /// <summary>Received quantity in stock UOM = ReceivedQty × ConversionFactor (ERPNext PR #68233 / commit c882ab662d).</summary>
    public decimal ReceivedStockQty => Math.Round(ReceivedQty * ConversionFactor, 4, MidpointRounding.AwayFromZero);

    /// <summary>Rejected quantity in stock UOM = RejectedQty × ConversionFactor (PR #51968 / commit 343ee9695b).</summary>
    public decimal RejectedStockQty => RejectedQty * ConversionFactor;

    /// <summary>
    /// Combined accepted + rejected quantity in stock UOM rounded once at 4 decimals
    /// per ERPNext PR #66692 (get_stock_qty(row, row.qty + row.rejected_qty)) so
    /// fractional UOM splits leave no residual balance in the in-transit warehouse.
    /// </summary>
    public decimal TotalReceivedStockQty => Math.Round((Quantity + RejectedQty) * ConversionFactor, 4);

    /// <summary>Rate per stock UOM = UnitPrice / ConversionFactor (gotcha #198).</summary>
    public decimal StockUomRate => ConversionFactor > 0 ? Math.Round(UnitPrice / ConversionFactor, 4) : UnitPrice;

    /// <summary>
    /// Resets <see cref="ConversionFactor"/> to 1.0 when <see cref="Uom"/> matches <see cref="StockUom"/>
    /// before computing <see cref="StockUomRate"/> (per ERPNext commit 82c0595f3a).
    /// </summary>
    public decimal ResetConversionFactorAndGetStockUomRate()
    {
        if (!string.IsNullOrWhiteSpace(Uom) &&
            !string.IsNullOrWhiteSpace(StockUom) &&
            string.Equals(Uom, StockUom, StringComparison.OrdinalIgnoreCase))
        {
            ConversionFactor = 1.0m;
        }

        return StockUomRate;
    }

    /// <summary>Link back to the Purchase Order item being received.</summary>
    public Guid? PurchaseOrderItemId { get; set; }

    /// <summary>Link back to the Material Request item being received (ERPNext PR #60208 / commit ba48a9d0ad).</summary>
    public Guid? MaterialRequestItemId { get; set; }

    /// <summary>
    /// Invoice row these goods were billed on, when the invoice came first (ERPNext purchase_invoice_item).
    /// Never set on a return: ERPNext links those to the receipt row only.
    /// </summary>
    public Guid? PurchaseInvoiceItemId { get; set; }

    /// <summary>Receipt row being sent back, on a return (ERPNext purchase_receipt_item).</summary>
    public Guid? PurchaseReceiptItemId { get; set; }

    /// <summary>Source warehouse for internal transfer receipts. Must differ from target warehouse.</summary>
    public Guid? FromWarehouseId { get; set; }

    /// <summary>Target warehouse (item-level override). Falls back to receipt-level WarehouseId if null.</summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>
    /// Quantity already billed against this PR item (via Purchase Invoice).
    /// Per ERPNext: billed_amt tracking enables PR→PI billing status (PerBilled).
    /// </summary>
    public decimal BilledQty { get; set; }

    /// <summary>
    /// Fills <see cref="ReceivedQty"/> from <c>Quantity + RejectedQty</c> rounded to <paramref name="precision"/>
    /// when <see cref="ReceivedQty"/> is 0 and either accepted or rejected qty is non-zero
    /// per ERPNext PR #68233 (commits c882ab662d and cf4c5b043b, <c>set_received_qty</c>),
    /// so <see cref="ReceivedStockQty"/> is populated on the first save before stock UOM conversion.
    /// </summary>
    public void SetReceivedQty(int precision = 4)
    {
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
        SetReceivedQty(precision);

        if (!isReturn)
        {
            if (Quantity < 0 || RejectedQty < 0 || ReceivedQty < 0)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Accepted, rejected, and received quantities cannot be negative on non-return receipts.");
            }

            if (Math.Abs(Math.Round(ReceivedQty, precision, MidpointRounding.AwayFromZero) - Math.Round(Quantity + RejectedQty, precision, MidpointRounding.AwayFromZero)) > 0.0001m)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Received Qty ({ReceivedQty}) must equal Accepted Qty ({Quantity}) + Rejected Qty ({RejectedQty}).");
            }
        }
        else
        {
            if (Quantity > 0 || RejectedQty > 0 || ReceivedQty > 0)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Accepted, rejected, and received quantities must be negative on return receipts.");
            }

            if (Math.Abs(Math.Round(ReceivedQty, precision, MidpointRounding.AwayFromZero) - Math.Round(Quantity + RejectedQty, precision, MidpointRounding.AwayFromZero)) > 0.0001m)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Received Qty ({ReceivedQty}) must equal Accepted Qty ({Quantity}) + Rejected Qty ({RejectedQty}).");
            }
        }
    }

    /// <summary>
    /// Amount allocated from Landed Cost Vouchers to this item.
    /// Per ERPNext PR #57475: When calculating purchase expense GL entries,
    /// this amount is DEDUCTED from the item's valuation-based amount to prevent
    /// double-counting (LCV creates its own GL entries for the landed cost portion).
    /// Formula: purchase_expense_gl_amount = (valuation_rate × stock_qty) - LandedCostVoucherAmount
    /// </summary>
    public decimal LandedCostVoucherAmount { get; set; }

    /// <summary>Whether this individual row is closed (per ERPNext PR #57596).</summary>
    public bool IsClosed { get; set; }

    /// <summary>
    /// Effective billable quantity: Quantity, or RejectedQty when Quantity is 0,
    /// or Quantity + RejectedQty when billing exceeds Quantity (PR #58885 / commit 3761eb8cbe).
    /// </summary>
    public decimal BillableQty
    {
        get
        {
            var absQty = Math.Abs(Quantity);
            if (absQty == 0 && RejectedQty > 0)
                return Math.Abs(RejectedQty);
            if (Math.Abs(BilledQty) > absQty && RejectedQty > 0)
                return Math.Max(absQty + Math.Abs(RejectedQty), Math.Abs(BilledQty));
            return absQty;
        }
    }

    /// <summary>Pending billing quantity = BillableQty - BilledQty. 0 if closed.</summary>
    public decimal PendingBillingQty => IsClosed ? 0 : Math.Max(0, Math.Round(BillableQty - Math.Abs(BilledQty), 4));

    /// <summary>
    /// Cumulative variance between what Purchase Invoices billed this item at and this PR item's
    /// own receipt-time UnitPrice: SUM((piItem.UnitPrice - UnitPrice) × billedQty) across every PI
    /// that has billed against this row. Positive = billed higher than received (understated cost
    /// at receipt time); negative = billed lower (overstated).
    /// Per ERPNext `billing_status.py` (`amount_difference_with_purchase_invoice`): tracked per-row
    /// as the reference for a later incoming-rate/valuation adjustment. MyERP tracks the variance
    /// itself here; the adjust-incoming-rate + stock-revaluation cascade ERPNext performs when
    /// `adjust_incoming_rate` is enabled is a separate, larger, not-yet-migrated feature — this
    /// field is deliberately informational-only for now (see purchase-receipt-full.md "Billing
    /// Rate Variance Tracking").
    /// </summary>
    public decimal AmountDifferenceWithPurchaseInvoice { get; set; }

    /// <summary>
    /// Calculated purchase expense GL amount.
    /// Per PR #57475: deducts landed cost voucher amount to prevent double-counting.
    /// </summary>
    public decimal PurchaseExpenseGlAmount => (Quantity * UnitPrice) - LandedCostVoucherAmount;

    /// <summary>
    /// Computes purchase expense GL amount after deducting landed cost voucher amount in transaction currency.
    /// Per ERPNext PR #58575 / commit 9cb736a271: prorate landed cost charge into transaction currency.
    /// </summary>
    public decimal GetPurchaseExpenseGlAmount(decimal exchangeRate = 1m)
    {
        var lcvInTxnCurrency = exchangeRate > 0
            ? LandedCostVoucherAmount / exchangeRate
            : LandedCostVoucherAmount;
        return (Quantity * UnitPrice) - lcvInTxnCurrency;
    }

    protected PurchaseReceiptItem() { }

    public PurchaseReceiptItem(
        Guid id, Guid purchaseReceiptId, Guid itemId,
        string description, decimal quantity, decimal unitPrice, decimal taxAmount,
        string uom = "Unit", Guid? purchaseOrderItemId = null, Guid? materialRequestItemId = null)
        : base(id)
    {
        PurchaseReceiptId = purchaseReceiptId;
        ItemId = itemId;
        Description = description;
        Quantity = quantity;
        UnitPrice = unitPrice;
        TaxAmount = taxAmount;
        Uom = uom;
        PurchaseOrderItemId = purchaseOrderItemId;
        MaterialRequestItemId = materialRequestItemId;
    }
}
