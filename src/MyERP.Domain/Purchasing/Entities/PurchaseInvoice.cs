using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting.DomainServices;
using MyERP.Core;
using MyERP.Sales;
using MyERP.Tax;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Purchase Invoice — records supplier bills.
/// Maps to ERPNext accounts/doctype/purchase_invoice.
/// Implements IAccountableDocument for automatic GL posting.
/// </summary>
public class PurchaseInvoice : FullAuditedAggregateRoot<Guid>, IMultiTenant, IAccountableDocument, IAmendable
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid? BranchId { get; set; }

    public string InvoiceNumber { get; set; } = null!;

    /// <summary>Supplier's own invoice number.</summary>
    public string? SupplierInvoiceNumber { get; set; }

    public DateTime IssueDate { get; set; }
    public DateTime? DueDate { get; set; }

    /// <summary>Billing period start date (for recurring billing / service periods).</summary>
    public DateTime? FromDate { get; set; }

    /// <summary>Billing period end date (for recurring billing / service periods).</summary>
    public DateTime? ToDate { get; set; }

    public Guid SupplierId { get; set; }

    /// <summary>Supplier TIN — for LHDN e-Invoice.</summary>
    public string? SupplierTin { get; set; }

    /// <summary>Buyer TIN (company's TIN) — for LHDN e-Invoice.</summary>
    public string? BuyerTin { get; set; }

    // Amounts
    public string CurrencyCode { get; set; } = "MYR";
    public decimal ExchangeRate { get; set; } = 1m;

    /// <summary>
    /// Whether the exchange rate was fetched for the invoice's posting date rather than copied from the Purchase Order.
    /// Per ERPNext PR #60180 (Buying Settings: use_transaction_date_exchange_rate).
    /// </summary>
    public bool UseTransactionDateExchangeRate { get; set; }

    /// <summary>Buying Price List — defaults from Supplier.DefaultPriceListId, overridable per invoice.</summary>
    public Guid? PriceListId { get; set; }

    public decimal NetTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal AmountPaid { get; set; }
    public decimal OutstandingAmount => GrandTotal - AmountPaid - WriteOffAmount - TotalAdvance;

    // Discount on grand total
    public decimal AdditionalDiscountPercentage { get; set; }
    public decimal DiscountAmount { get; set; }

    /// <summary>"GrandTotal" (default) or "NetTotal" — the total the discount refers to.</summary>
    public string? ApplyDiscountOn { get; set; }

    // Base (company) currency amounts
    public decimal BaseNetTotal { get; set; }
    public decimal BaseTaxAmount { get; set; }
    public decimal BaseGrandTotal { get; set; }
    public decimal BaseOutstandingAmount => BaseGrandTotal - ((AmountPaid + WriteOffAmount + TotalAdvance) * ExchangeRate);

    /// <summary>If true, this is an opening balance entry (for go-live migration).</summary>
    public bool IsOpening { get; set; }

    /// <summary>Payable account (credit_to). Must match original on debit notes.</summary>
    public Guid CreditToAccountId { get; set; }

    /// <summary>Payment terms template for auto-generating due dates.</summary>
    public Guid? PaymentTermsTemplateId { get; set; }

    /// <summary>Billing address (auto-resolved from Supplier on create).</summary>
    public Guid? BillingAddressId { get; set; }

    /// <summary>Source Subscription ID when generated from recurring supplier subscription billing.</summary>
    public Guid? SubscriptionId { get; set; }

    /// <summary>If true, this is a return (debit note).</summary>
    public bool IsReturn { get; set; }

    /// <summary>
    /// If true, this is a debit note / supplementary charge.
    /// Per ERPNext: cannot update stock (financial-only), mutually exclusive with IsReturn.
    /// </summary>
    public bool IsDebitNote { get; set; }

    /// <summary>
    /// If true and IsReturn=true, this is a return refund (LHDN Document Type Code 14 : Self-billed Refund Note).
    /// Per MyInvois PR #37d716d / submit_purchase.py.
    /// </summary>
    public bool IsReturnRefund { get; set; }

    /// <summary>If true, this invoice is for subcontracted service.</summary>
    public bool IsSubcontracted { get; set; }

    /// <summary>If true, stock movements are created on submit (direct purchase without PR).</summary>
    public bool UpdateStock { get; set; }

    /// <summary>Warehouse for stock receipt when UpdateStock=true.</summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>Default warehouse for rejected goods when UpdateStock=true.</summary>
    public Guid? RejectedWarehouseId { get; set; }

    /// <summary>When true, rejected quantity is billed on this invoice (PR #59258 / commit 16b1be814c).</summary>
    public bool BillsRejectedQuantity { get; set; }

    /// <summary>
    /// When true, return/debit note updates (reduces) billed quantity on linked Purchase Orders.
    /// Per ERPNext PR #61336 / PR #59947 / purchase_invoice.py.
    /// </summary>
    public bool UpdateBilledAmountInPurchaseOrder { get; set; } = true;

    /// <summary>
    /// Indicates whether batch validation (expiry, disabled) is required for this invoice.
    /// Per ERPNext PR #65127 (commits 260f861238, 5fd78f5a90, b3c2658f7f):
    /// An invoice without Update Stock moves no stock, so its batches were checked when they moved.
    /// </summary>
    public bool IsBatchCheckNeeded => UpdateStock;

    /// <summary>Percentage of total qty received (0-100). Equals 100 when UpdateStock=true.</summary>
    public decimal PerReceived
    {
        get
        {
            if (UpdateStock) return 100m;
            if (_items.Count == 0) return 0m;
            var totalQty = _items.Sum(i => i.Quantity);
            if (totalQty <= 0) return 0m;
            var receivedQty = _items.Sum(i => Math.Min(Math.Max(0, i.ReceivedQty), i.Quantity));
            return Math.Round(receivedQty / totalQty * 100m, 2);
        }
    }

    /// <summary>Original invoice this return is against.</summary>
    public Guid? ReturnAgainstId { get; set; }

    /// <summary>
    /// For Debit Notes/returns when the original invoice was created outside the system
    /// (e.g. supplier's external invoice or pre-e-invoice migration). Maps to LHDN BillingReference cbc:ID.
    /// </summary>
    public string? OriginalInvoiceNumber { get; set; }

    /// <summary>
    /// For Debit Notes/returns when the original invoice was created outside the system.
    /// Maps to LHDN BillingReference cbc:UUID.
    /// </summary>
    public string? OriginalInvoiceUuid { get; set; }

    /// <summary>Linked Sales Invoice ID from inter-company transaction.</summary>
    public Guid? InterCompanyInvoiceId { get; set; }

    // Amendment support
    public Guid? AmendedFromId { get; set; }
    public int AmendmentIndex { get; set; }

    // Workflow
    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    // LHDN e-Invoice fields
    public EInvoiceDocumentType? EInvoiceDocType { get; set; }
    public EInvoiceStatus EInvoiceStatus { get; set; } = EInvoiceStatus.NotSubmitted;
    public string? LhdnUuid { get; set; }
    public Guid? LhdnSubmissionId { get; set; }
    public DateTime? LhdnSubmittedAt { get; set; }
    public string? LhdnLongId { get; set; }
    public string? QrCodeUrl { get; set; }
    /// <summary>
    /// Whether this invoice should be submitted to LHDN e-Invoice.
    /// Maps to MyInvois custom_is_submit_to_lhdn. Default: true.
    /// </summary>
    public bool IsSubmitToLhdn { get; set; } = true;

    public Guid? TermsAndConditionsId { get; set; }
    private string? _terms;

    /// <summary>Terms HTML, sanitized on write per ERPNext PR #69154/#69515.</summary>
    public string? Terms
    {
        get => _terms;
        set => _terms = value == null
            ? null
            : MyERP.Core.DomainServices.TransactionValidationService.SanitizeRichTextInput(value);
    }
    public string? Notes { get; set; }

    // Advance payment tracking
    /// <summary>Total advance payments allocated against this invoice.</summary>
    public decimal TotalAdvance { get; set; }

    /// <summary>Write-off amount. Reduces outstanding without payment.</summary>
    public decimal WriteOffAmount { get; set; }

    /// <summary>Write-off GL account.</summary>
    public Guid? WriteOffAccountId { get; set; }

    /// <summary>Write-off cost center.</summary>
    public Guid? WriteOffCostCenterId { get; set; }

    /// <summary>Invoice-level hold, independent of Supplier.HoldType. Blocks Payment Entry against this invoice.</summary>
    public bool OnHold { get; set; }

    /// <summary>Reason for the hold. Cleared automatically when OnHold is lifted.</summary>
    public string? HoldComment { get; set; }

    /// <summary>Date the hold auto-releases. Must be a future date when set. Null = held indefinitely.</summary>
    public DateTime? ReleaseDate { get; set; }

    /// <summary>Cost center for departmental expense attribution.</summary>
    public Guid? CostCenterId { get; set; }

    /// <summary>Project for project-wise cost tracking.</summary>
    public Guid? ProjectId { get; set; }

    // Rounded total
    /// <summary>Grand total rounded to nearest whole number.</summary>
    public decimal RoundedTotal { get; set; }

    /// <summary>Rounding adjustment = RoundedTotal - GrandTotal.</summary>
    public decimal RoundingAdjustment { get; set; }

    /// <summary>Base currency rounded total.</summary>
    public decimal BaseRoundedTotal { get; set; }

    /// <summary>Base currency rounding adjustment.</summary>
    public decimal BaseRoundingAdjustment { get; set; }

    /// <summary>Whether rounding is disabled for this invoice.</summary>
    public bool DisableRoundedTotal { get; set; }

    /// <summary>
    /// Whether the invoice is overdue (past due date with outstanding balance).
    /// Per ERPNext: overdue detection is AMOUNT-based for payment schedules.
    /// </summary>
    public bool IsOverdue => Status == DocumentStatus.Posted
        && !IsReturn
        && OutstandingAmount > 0.01m
        && DueDate.HasValue
        && DueDate.Value.Date < DateTime.UtcNow.Date;

    private readonly List<PurchaseInvoiceItem> _items = new();
    /// <summary>Rows in document order (Idx), since the database gives no ordering guarantee.</summary>
    public IReadOnlyList<PurchaseInvoiceItem> Items => _items.OrderBy(i => i.Idx).ThenBy(i => i.CreationTime).ToList();

    // IAccountableDocument
    string IAccountableDocument.DocumentType => "PurchaseInvoice";
    Guid? IAccountableDocument.CustomerId => null;
    Guid? IAccountableDocument.SupplierId => SupplierId;
    DateTime IAccountableDocument.PostingDate => IssueDate;
    decimal IAccountableDocument.PurchaseExpenseTotal => _items.Sum(i => i.GetPurchaseExpenseGlAmount(ExchangeRate));
    string? IAccountableDocument.AgainstVoucherType => IsReturn && ReturnAgainstId.HasValue ? "PurchaseInvoice" : null;
    Guid? IAccountableDocument.AgainstVoucherId => IsReturn ? ReturnAgainstId : null;

    protected PurchaseInvoice() { }

    public PurchaseInvoice(Guid id, Guid companyId, Guid supplierId, string invoiceNumber, DateTime issueDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        SupplierId = Check.NotDefaultOrNull<Guid>(supplierId, nameof(supplierId));
        InvoiceNumber = Check.NotNullOrWhiteSpace(invoiceNumber, nameof(invoiceNumber), PurchaseInvoiceConsts.MaxInvoiceNumberLength);
        IssueDate = issueDate;
        TenantId = tenantId;
    }

    /// <summary>
    /// Adds an invoiced line. <paramref name="warehouseId"/> is an item-level override of the
    /// invoice's warehouse, used by update_stock invoices whose qty is split across warehouses.
    /// Null keeps the invoice-level warehouse.
    /// </summary>
    public void AddItem(
        Guid itemId,
        string description,
        decimal quantity,
        decimal unitPrice,
        decimal taxAmount,
        string uom = "Unit",
        Guid? warehouseId = null,
        decimal receivedQty = 0,
        decimal rejectedQty = 0,
        Guid? rejectedWarehouseId = null,
        Guid? materialRequestItemId = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Check.NotDefaultOrNull<Guid>(itemId, nameof(itemId));

        // Normal invoices: qty or rejectedQty must be positive. Returns (IsReturn=true): must be negative.
        if (!IsReturn && quantity <= 0 && rejectedQty <= 0)
            throw new ArgumentException("Quantity or RejectedQty must be positive for non-return invoices.", nameof(quantity));

        var item = new PurchaseInvoiceItem(
            Guid.NewGuid(), Id, itemId, description, quantity, unitPrice, taxAmount, uom, materialRequestItemId)
        {
            Idx = _items.Count,
            WarehouseId = warehouseId,
            ReceivedQty = receivedQty,
            RejectedQty = rejectedQty,
            RejectedWarehouseId = rejectedWarehouseId ?? RejectedWarehouseId,
            BillsRejectedQuantity = BillsRejectedQuantity
        };
        item.SetReceivedQty(UpdateStock);
        if (!IsReturn && (quantity < 0 || rejectedQty < 0 || receivedQty < 0))
        {
            item.ValidateAcceptedRejectedQty(IsReturn);
        }
        else if (receivedQty != 0 && Math.Abs(receivedQty - (quantity + rejectedQty)) > 0.0001m)
        {
            item.ValidateAcceptedRejectedQty(IsReturn);
        }
        _items.Add(item);

        RecalculateTotals();
    }

    public void ClearItems()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        _items.Clear();
        RecalculateTotals();
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Per ERPNext: To Date cannot be before From Date
        if (FromDate.HasValue && ToDate.HasValue && FromDate.Value.Date > ToDate.Value.Date)
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);

        // Per DO-NOT: opening invoices with update_stock=true are blocked (accounting-only)
        if (IsOpening && UpdateStock)
            throw new BusinessException(MyERPDomainErrorCodes.OpeningInvoiceCannotUpdateStock)
                .WithData("documentType", "Purchase Invoice");

        // Per DO-NOT / gotcha #3846: update_stock cannot be enabled when items reference Purchase Receipts (prevents double SLE)
        if (UpdateStock && _items.Any(i => i.PurchaseReceiptItemId.HasValue))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot enable Update Stock when invoice contains items linked to Purchase Receipts.");
        }

        // Validate accepted/rejected quantities and warehouse per ERPNext buying_controller (gotchas #488, #3197)
        foreach (var item in _items)
        {
            if (UpdateStock)
            {
                item.ValidateAcceptedRejectedQty(IsReturn);
            }
            if (UpdateStock && item.RejectedQty != 0 && !item.RejectedWarehouseId.HasValue && !RejectedWarehouseId.HasValue)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Rejected Warehouse is required for item '{item.Description}' when Rejected Qty is non-zero.");
            }
        }

        // Clear stale deferred expense fields on non-deferred items (ERPNext PR #57140)
        foreach (var item in _items.Where(i => !i.EnableDeferredExpense))
        {
            item.ServiceStartDate = null;
            item.ServiceEndDate = null;
            item.ServiceStopDate = null;
            item.DeferredExpenseAccountId = null;
        }

        // Validate deferred expense service dates (per ERPNext accounts/deferred_revenue.py, gotcha #1624)
        foreach (var item in _items.Where(i => i.EnableDeferredExpense))
        {
            if (!item.ServiceStartDate.HasValue || !item.ServiceEndDate.HasValue)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Service Start Date and Service End Date are mandatory for deferred expense items.");
            }
            if (item.ServiceStartDate.Value > item.ServiceEndDate.Value)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Service Start Date cannot be after Service End Date.");
            }
            if (IssueDate.Date > item.ServiceEndDate.Value.Date)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Service End Date cannot be before Invoice Posting Date.");
            }
            if (item.ServiceStopDate.HasValue)
            {
                if (item.ServiceStopDate.Value < item.ServiceStartDate.Value)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Service Stop Date cannot be before Service Start Date.");
                }
                if (item.ServiceStopDate.Value > item.ServiceEndDate.Value)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Service Stop Date cannot be after Service End Date.");
                }
            }
        }

        // Validate from_warehouse and UOM conversion factor per ERPNext buying/stock controller
        foreach (var item in _items)
        {
            // Auto-correct conversion factor when UOM equals StockUOM (gotcha #6171)
            if (!string.IsNullOrEmpty(item.Uom) && !string.IsNullOrEmpty(item.StockUom)
                && string.Equals(item.Uom, item.StockUom, StringComparison.OrdinalIgnoreCase)
                && item.ConversionFactor != 1.0m)
            {
                item.ConversionFactor = 1.0m;
            }

            // From Warehouse validation (gotcha #6179)
            if (item.FromWarehouseId.HasValue)
            {
                if (IsSubcontracted)
                    throw new BusinessException(MyERPDomainErrorCodes.FromWarehouseOnSubcontractedDocument);

                var targetWarehouse = item.WarehouseId ?? WarehouseId;
                if (targetWarehouse.HasValue && item.FromWarehouseId.Value == targetWarehouse.Value)
                    throw new BusinessException(MyERPDomainErrorCodes.FromWarehouseEqualsTargetWarehouse);
            }
        }

        if (IsReturn && !_items.Any(i => i.Quantity < 0 || i.RejectedQty < 0))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "At least one item must be entered with negative quantity in a return document.");
        }

        ValidateDebitNote();
        ValidateEInvoiceDocumentType();
        ResetReceiptQty();

        Status = DocumentStatus.Submitted;
        AddLocalEvent(new PurchaseInvoiceSubmittedEvent(this));
    }

    /// <summary>
    /// Clears received and rejected quantities left over from Update Stock once it is turned off,
    /// preserving rows that are linked to an existing Purchase Receipt item.
    /// Per ERPNext PR #68338 (commit 3496853eae / PurchaseInvoice.reset_receipt_qty).
    /// </summary>
    public void ResetReceiptQty()
    {
        if (UpdateStock)
        {
            return;
        }

        foreach (var item in _items)
        {
            if (!item.PurchaseReceiptItemId.HasValue)
            {
                item.ReceivedQty = 0m;
                item.RejectedQty = 0m;
            }
            else if (IsReturn)
            {
                // Per ERPNext commit 2f2e054fc8: keep a debit note's received qty in step with its returned qty
                item.ReceivedQty = Math.Round(item.Quantity + item.RejectedQty, 4, MidpointRounding.AwayFromZero);
            }
        }
    }

    /// <summary>
    /// Validates Debit Note constraints per ERPNext and MyInvois rules:
    /// - Cannot update stock (debit note is financial only)
    /// - Mutually exclusive with IsReturn
    /// </summary>
    public void ValidateDebitNote()
    {
        if (IsDebitNote && IsReturn)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed,
                "A document cannot be both a Return and a Debit Note.")
                .WithData("detail", "Purchase Invoice cannot be both a Return and a Debit Note.");
        }

        if (IsDebitNote && UpdateStock)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed,
                "You cannot update stock for a Debit Note. A Debit Note is a financial document that should not affect inventory. Please disable 'Update Stock'.")
                .WithData("detail", "You cannot update stock for a Debit Note. A Debit Note is a financial document that should not affect inventory. Please disable 'Update Stock'.");
        }
    }

    /// <summary>
    /// Validates consistency between EInvoiceDocType and transaction flags (IsReturn, IsReturnRefund, IsDebitNote)
    /// per LHDN MyInvois regulations (commit 37d716d).
    /// </summary>
    public void ValidateEInvoiceDocumentType()
    {
        if (!EInvoiceDocType.HasValue) return;

        if (IsDebitNote && EInvoiceDocType != EInvoiceDocumentType.SelfBilledDebitNote && EInvoiceDocType != EInvoiceDocumentType.DebitNote)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "As per LHDN Regulation, choose the e-Invoice document type as 'Self-Billed Debit Note'.");
        }

        if (IsReturn && !IsReturnRefund && EInvoiceDocType != EInvoiceDocumentType.SelfBilledCreditNote && EInvoiceDocType != EInvoiceDocumentType.CreditNote)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "As per LHDN Regulation, choose the e-Invoice document type as 'Self-Billed Credit Note'.");
        }

        if (IsReturn && IsReturnRefund && EInvoiceDocType != EInvoiceDocumentType.SelfBilledRefundNote && EInvoiceDocType != EInvoiceDocumentType.RefundNote)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "As per LHDN Regulation, choose the e-Invoice document type as 'Self-Billed Refund Note'.");
        }

        if (!IsReturn && !IsDebitNote && EInvoiceDocType is EInvoiceDocumentType.SelfBilledCreditNote or EInvoiceDocumentType.SelfBilledDebitNote or EInvoiceDocumentType.SelfBilledRefundNote or EInvoiceDocumentType.CreditNote or EInvoiceDocumentType.DebitNote or EInvoiceDocumentType.RefundNote)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Standard Purchase Invoice cannot use Self-Billed Credit Note, Debit Note, or Refund Note e-Invoice document type.");
        }
    }

    public void Post()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Posted;
        AddLocalEvent(new PurchaseInvoicePostedEvent(this));
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Posted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
        AddLocalEvent(new PurchaseInvoiceCancelledEvent(this));
    }

    public void ApplyRounding()
    {
        if (DisableRoundedTotal)
        {
            RoundedTotal = GrandTotal;
            RoundingAdjustment = 0;
            BaseRoundedTotal = BaseGrandTotal;
            BaseRoundingAdjustment = 0;
            return;
        }

        RoundedTotal = Math.Round(GrandTotal, 0, MidpointRounding.AwayFromZero);
        RoundingAdjustment = RoundedTotal - GrandTotal;
        BaseRoundedTotal = Math.Round(BaseGrandTotal, 0, MidpointRounding.AwayFromZero);
        BaseRoundingAdjustment = BaseRoundedTotal - BaseGrandTotal;
    }

    public void SetWriteOff(decimal amount, Guid? writeOffAccountId = null, Guid? writeOffCostCenterId = null)
    {
        if (amount < 0) throw new ArgumentException("Write-off amount cannot be negative.", nameof(amount));
        if (amount > OutstandingAmount + WriteOffAmount)
            throw new ArgumentException("Write-off amount exceeds outstanding.", nameof(amount));

        WriteOffAmount = amount;
        WriteOffAccountId = writeOffAccountId;
        WriteOffCostCenterId = writeOffCostCenterId;
    }

    /// <summary>
    /// Validates that the write-off amount does not exceed the invoice total by magnitude
    /// per ERPNext PR #72288 (<c>PurchaseInvoice.validate_write_off_amount</c>).
    /// Uses absolute values so return/debit notes with negative totals are validated symmetrically.
    /// </summary>
    public void ValidateWriteOffAmount(decimal writeOffAmount, int precision = 2)
    {
        var effectiveTotal = (!DisableRoundedTotal && RoundedTotal != 0m) ? RoundedTotal : GrandTotal;
        var absWriteOff = Math.Abs(Math.Round(writeOffAmount, precision, MidpointRounding.AwayFromZero));
        var absTotal = Math.Abs(Math.Round(effectiveTotal, precision, MidpointRounding.AwayFromZero));

        if (absWriteOff > absTotal)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("writeOffAmount", writeOffAmount)
                .WithData("invoiceTotal", absTotal)
                .WithData("detail", $"Write Off Amount cannot be greater than {absTotal:F2}.");
        }
    }

    /// <summary>
    /// Computes the maximum advance amount allocatable to this invoice, leaving room for write-off
    /// per ERPNext PR #71710 (<c>advances.get_amount_to_allocate</c>).
    /// </summary>
    public decimal GetMaxAllocatableAdvanceAmount(bool partyCurrencyMatchesCompanyCurrency = true, int precision = 2)
    {
        if (partyCurrencyMatchesCompanyCurrency)
        {
            var effectiveBaseTotal = (!DisableRoundedTotal && BaseRoundedTotal != 0m) ? BaseRoundedTotal : BaseGrandTotal;
            var baseWriteOff = Math.Round(WriteOffAmount * (ExchangeRate > 0m ? ExchangeRate : 1m), precision, MidpointRounding.AwayFromZero);
            return Math.Round(effectiveBaseTotal - baseWriteOff, precision, MidpointRounding.AwayFromZero);
        }

        var effectiveTotal = (!DisableRoundedTotal && RoundedTotal != 0m) ? RoundedTotal : GrandTotal;
        return Math.Round(effectiveTotal - WriteOffAmount, precision, MidpointRounding.AwayFromZero);
    }

    public void SetTotalAdvance(decimal amount)
    {
        if (amount < 0) throw new ArgumentException("Advance amount cannot be negative.", nameof(amount));
        TotalAdvance = amount;
    }

    /// <summary>
    /// Blocks or unblocks this invoice from payment, independent of any Supplier-level hold.
    /// Per ERPNext purchase_invoice.py: release_date must be a future date when set, and is
    /// cleared automatically when the hold itself is lifted (before_save cleanup) so a stale
    /// date can't linger and silently un-block a later re-hold.
    /// </summary>
    public void SetHold(bool onHold, string? holdComment, DateTime? releaseDate)
    {
        if (onHold && releaseDate.HasValue && releaseDate.Value.Date <= DateTime.UtcNow.Date)
            throw new BusinessException(MyERPDomainErrorCodes.ReleaseDateMustBeFuture);

        OnHold = onHold;
        HoldComment = onHold
            ? MyERP.Core.DomainServices.TransactionValidationService.SanitizeRichTextInput(holdComment)
            : null;
        ReleaseDate = onHold ? releaseDate : null;
    }

    /// <summary>
    /// True when this invoice itself is blocked from payment — on hold with no release date,
    /// or a release date that hasn't arrived yet. Independent of Supplier.HoldType.
    /// </summary>
    public bool IsBlocked => IsBlockedOnDate(DateTime.UtcNow);

    /// <summary>
    /// Checks if invoice is blocked as of a specific date (e.g. Journal Entry posting date).
    /// Per ERPNext PR #65786: release_date > date (unblocked ON the release date itself).
    /// </summary>
    public bool IsBlockedOnDate(DateTime date) => OnHold && (!ReleaseDate.HasValue || ReleaseDate.Value.Date > date.Date);

    /// <summary>
    /// Computes default <c>PaidAmount</c> (in invoice currency), <c>BasePaidAmount</c> (in company currency),
    /// and remaining <c>OutstandingAmount</c> (in party account currency) when <c>IsPaid</c> is enabled without
    /// an explicit paid amount per ERPNext PR #70449 (commit <c>3e86e50be3</c>, <c>set_default_paid_amount</c>)
    /// and PR #71712 (standalone paid debit notes carry negative outstanding and must also default paid amount).
    /// Converts party-account-currency outstanding into invoice currency when they differ instead of copying
    /// the company-currency outstanding verbatim into the foreign-currency <c>PaidAmount</c>.
    /// </summary>
    public static (decimal PaidAmount, decimal BasePaidAmount, decimal RemainingOutstanding) ComputeDefaultPaidAmountInInvoiceCurrency(
        decimal outstandingAmount,
        string? partyAccountCurrency,
        string? invoiceCurrency,
        decimal conversionRate,
        int precision = 2)
    {
        if (outstandingAmount == 0m)
            return (0m, 0m, 0m);

        var rate = conversionRate > 0m ? conversionRate : 1m;
        var inInvoiceCurrency = string.Equals(
            partyAccountCurrency?.Trim(),
            invoiceCurrency?.Trim(),
            StringComparison.OrdinalIgnoreCase);

        var paidAmount = Math.Round(
            inInvoiceCurrency ? outstandingAmount : (outstandingAmount / rate),
            precision,
            MidpointRounding.AwayFromZero);

        var basePaidAmount = Math.Round(paidAmount * rate, precision, MidpointRounding.AwayFromZero);
        var paidInPartyCurrency = inInvoiceCurrency ? paidAmount : basePaidAmount;
        var remainingOutstanding = Math.Round(outstandingAmount - paidInPartyCurrency, precision, MidpointRounding.AwayFromZero);

        return (paidAmount, basePaidAmount, remainingOutstanding);
    }

    /// <summary>
    /// Determines whether a submitted Purchase Invoice counts toward Purchase Receipt billed amount and
    /// invoiced quantity per ERPNext commits aaf14c614b, b2b7689e47, 80abaf8385, and 00a2402839:
    /// - Non-return invoices always count.
    /// - Return/debit notes against a Purchase Return row always count (regardless of flag).
    /// - Return/debit notes against a normal Purchase Receipt count ONLY when
    ///   <paramref name="updateBilledAmountInPurchaseReceipt"/> is <c>true</c>.
    /// </summary>
    public static bool CountsTowardPurchaseReceiptBilling(
        bool isReturn,
        bool updateBilledAmountInPurchaseReceipt,
        bool isPurchaseReturnRow = false)
    {
        if (!isReturn || isPurchaseReturnRow)
        {
            return true;
        }

        return updateBilledAmountInPurchaseReceipt;
    }

    /// <summary>
    /// Aggregates billed quantity and billed amount against a Purchase Receipt item while excluding
    /// receipt-neutral debit notes (<c>IsReturn == true &amp;&amp; !UpdateBilledAmountInPurchaseReceipt</c>)
    /// on non-return receipt rows per ERPNext commits b2b7689e47 and 80abaf8385.
    /// </summary>
    public static (decimal BilledQty, decimal BilledAmount) CalculateReceiptBilledTotalsExcludingNeutralDebitNotes(
        IEnumerable<(decimal Qty, decimal Amount, bool IsReturn, bool UpdateBilledAmountInPurchaseReceipt)> invoiceRows,
        bool isPurchaseReturnRow = false,
        int qtyPrecision = 4,
        int amountPrecision = 2)
    {
        decimal qty = 0m;
        decimal amount = 0m;

        foreach (var row in invoiceRows ?? Enumerable.Empty<(decimal, decimal, bool, bool)>())
        {
            if (!CountsTowardPurchaseReceiptBilling(row.IsReturn, row.UpdateBilledAmountInPurchaseReceipt, isPurchaseReturnRow))
            {
                continue;
            }

            qty += row.Qty;
            amount += row.Amount;
        }

        return (
            Math.Round(qty, qtyPrecision, MidpointRounding.AwayFromZero),
            Math.Round(amount, amountPrecision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Aggregates submitted invoiced quantity per Purchase Receipt item row while excluding receipt-neutral
    /// debit notes (<c>IsReturn == true &amp;&amp; !UpdateBilledAmountInPurchaseReceipt</c>) per ERPNext PR #72158
    /// (commit <c>d327320e4b</c>, <c>purchase_receipt/mapper.py: get_invoiced_qty_map</c>).
    /// Ensures a credit/debit note that does not touch the Purchase Receipt does not reduce invoiced qty
    /// and re-open already-invoiced receipt quantity for duplicate invoicing.
    /// </summary>
    public static Dictionary<Guid, decimal> CalculateInvoicedQtyByPurchaseReceiptItem(
        IEnumerable<(Guid PurchaseReceiptItemId, decimal Qty, bool IsSubmitted, bool IsReturn, bool UpdateBilledAmountInPurchaseReceipt)> invoiceRows,
        int qtyPrecision = 4)
    {
        var map = new Dictionary<Guid, decimal>();
        foreach (var row in invoiceRows ?? Enumerable.Empty<(Guid, decimal, bool, bool, bool)>())
        {
            if (!row.IsSubmitted || row.PurchaseReceiptItemId == Guid.Empty)
            {
                continue;
            }

            if (row.IsReturn && !row.UpdateBilledAmountInPurchaseReceipt)
            {
                continue;
            }

            map[row.PurchaseReceiptItemId] = Math.Round(
                map.GetValueOrDefault(row.PurchaseReceiptItemId, 0m) + row.Qty,
                qtyPrecision,
                MidpointRounding.AwayFromZero);
        }

        return map;
    }

    /// <summary>
    /// Resets receipt quantities when <c>UpdateStock</c> is off and keeps a debit note's
    /// <c>ReceivedQty</c> aligned with its edited return quantity per ERPNext PR #72053
    /// (<c>PurchaseInvoice.reset_receipt_qty</c>):
    /// - When <paramref name="updateStock"/> is true, leaves quantities untouched.
    /// - When <paramref name="purchaseReceiptItemId"/> is null, clears <c>(0, 0)</c>.
    /// - When <paramref name="isReturn"/> is true and linked to a receipt item, sets
    ///   <c>ReceivedQty = Round(rowQty + rowRejectedQty, qtyPrecision)</c> so <c>per_received</c>
    ///   cannot exceed 100% after reducing return qty.
    /// </summary>
    public static (decimal ReceivedQty, decimal RejectedQty) ResolveReceiptQtyWhenUpdateStockDisabled(
        bool updateStock,
        bool isReturn,
        Guid? purchaseReceiptItemId,
        decimal rowQty,
        decimal rowRejectedQty,
        decimal currentReceivedQty,
        int qtyPrecision = 4)
    {
        if (updateStock)
        {
            return (currentReceivedQty, rowRejectedQty);
        }

        if (!purchaseReceiptItemId.HasValue || purchaseReceiptItemId.Value == Guid.Empty)
        {
            return (0m, 0m);
        }

        if (isReturn)
        {
            var aligned = Math.Round(rowQty + rowRejectedQty, qtyPrecision, MidpointRounding.AwayFromZero);
            return (aligned, rowRejectedQty);
        }

        return (currentReceivedQty, rowRejectedQty);
    }

    /// <summary>
    /// Returns true when a Purchase Invoice counts toward Purchase Receipt billing
    /// per ERPNext PR #72163 (<c>purchase_receipt/services/billing_status.py: updates_receipt_billing</c>):
    /// regular invoices always count; debit notes (<c>isReturn == true</c>) count ONLY when
    /// <paramref name="updateBilledAmountInPurchaseReceipt"/> is enabled.
    /// </summary>
    public static bool UpdatesReceiptBilling(bool isReturn, bool updateBilledAmountInPurchaseReceipt)
    {
        return !isReturn || updateBilledAmountInPurchaseReceipt;
    }

    /// <summary>
    /// Sums submitted billed amounts per Purchase Receipt item row while excluding receipt-neutral
    /// debit notes (<c>isReturn &amp;&amp; !updateBilledAmountInPurchaseReceipt</c>) per ERPNext PR #72163
    /// (<c>get_billed_amount_against_pr</c>).
    /// </summary>
    public static Dictionary<Guid, decimal> CalculateBilledAmountAgainstPurchaseReceipt(
        IEnumerable<(Guid PurchaseReceiptItemId, decimal Amount, bool IsSubmitted, bool IsReturn, bool UpdateBilledAmountInPurchaseReceipt)>? rows,
        int precision = 2)
    {
        var result = new Dictionary<Guid, decimal>();
        if (rows == null)
        {
            return result;
        }

        foreach (var row in rows)
        {
            if (!row.IsSubmitted
                || row.PurchaseReceiptItemId == Guid.Empty
                || !UpdatesReceiptBilling(row.IsReturn, row.UpdateBilledAmountInPurchaseReceipt))
            {
                continue;
            }

            result[row.PurchaseReceiptItemId] = Math.Round(
                result.GetValueOrDefault(row.PurchaseReceiptItemId, 0m) + row.Amount,
                precision,
                MidpointRounding.AwayFromZero);
        }

        return result;
    }

    /// <summary>
    /// Sums submitted billed amounts directly against Purchase Order item rows (without PR links and
    /// with <c>UpdateStock == false</c>) while excluding receipt-neutral debit notes per ERPNext PR #72163
    /// (<c>get_billed_amount_against_po</c>).
    /// </summary>
    public static Dictionary<Guid, decimal> CalculateBilledAmountAgainstPurchaseOrderForReceipts(
        IEnumerable<(Guid PurchaseOrderItemId, Guid? PurchaseReceiptItemId, decimal Amount, bool IsSubmitted, bool UpdateStock, bool IsReturn, bool UpdateBilledAmountInPurchaseReceipt)>? rows,
        int precision = 2)
    {
        var result = new Dictionary<Guid, decimal>();
        if (rows == null)
        {
            return result;
        }

        foreach (var row in rows)
        {
            if (!row.IsSubmitted
                || row.PurchaseOrderItemId == Guid.Empty
                || (row.PurchaseReceiptItemId.HasValue && row.PurchaseReceiptItemId.Value != Guid.Empty)
                || row.UpdateStock
                || !UpdatesReceiptBilling(row.IsReturn, row.UpdateBilledAmountInPurchaseReceipt))
            {
                continue;
            }

            result[row.PurchaseOrderItemId] = Math.Round(
                result.GetValueOrDefault(row.PurchaseOrderItemId, 0m) + row.Amount,
                precision,
                MidpointRounding.AwayFromZero);
        }

        return result;
    }

    /// <summary>
    /// Determines whether multiple-billing validation should be skipped for a debit note
    /// per ERPNext PR #72163 (<c>billing_validation.py: validate_multiple_billing / has_return_reference</c>):
    /// a debit note made against a negative-amount return row (e.g. Purchase Return) is ALWAYS capped
    /// by that return row regardless of <paramref name="updateBilledFlag"/>; otherwise skips when
    /// <c>isReturn &amp;&amp; !updateBilledFlag</c>.
    /// </summary>
    public static bool ShouldSkipMultipleBillingValidationForDebitNote(
        bool isReturn,
        bool hasBillingFlag,
        bool updateBilledFlag,
        bool referencesNegativeReturnRow)
    {
        if (!hasBillingFlag)
        {
            return false;
        }

        if (isReturn && referencesNegativeReturnRow)
        {
            return false;
        }

        return isReturn && !updateBilledFlag;
    }

    /// <summary>
    /// Determines whether a Purchase Invoice item row must emit GL entries per ERPNext PR #63079
    /// (<c>purchase_invoice/services/gl_composer.py</c>): includes zero-price Standard Cost
    /// stock-updating purchases whenever <paramref name="voucherWiseStockValue"/> is non-zero,
    /// even when both <paramref name="baseNetAmount"/> and <paramref name="valuationRate"/> are 0.
    /// </summary>
    public static bool ShouldPostItemGlEntry(
        decimal baseNetAmount,
        bool updateStock,
        decimal valuationRate,
        decimal voucherWiseStockValue)
    {
        return baseNetAmount != 0m
            || (updateStock && (valuationRate != 0m || voucherWiseStockValue != 0m));
    }

    /// <summary>
    /// Sets the additional discount from a percentage or an amount and refreshes the totals.
    /// Call it once all rows are in place, because a percentage refers to their total.
    /// </summary>
    public void SetDocumentDiscount(decimal percentage, decimal amount, string? applyDiscountOn)
    {
        var baseAmount = DocumentDiscount.BaseAmount(
            _items.Sum(i => i.LineTotal), _items.Sum(i => i.TaxAmount), applyDiscountOn);
        (AdditionalDiscountPercentage, DiscountAmount) = DocumentDiscount.Resolve(percentage, amount, baseAmount);
        ApplyDiscountOn = DiscountAmount != 0m ? DocumentDiscount.Normalize(applyDiscountOn) : null;
        RecalculateTotals();
    }

    /// <summary>
    /// Gives a return the discount share of the invoice it reverses, so it credits what was
    /// actually charged for the returned rows rather than their undiscounted price.
    /// </summary>
    public void InheritDocumentDiscount(PurchaseInvoice original)
    {
        var originalBase = DocumentDiscount.BaseAmount(
            original._items.Sum(i => i.LineTotal), original._items.Sum(i => i.TaxAmount), original.ApplyDiscountOn);
        if (original.DiscountAmount == 0m || originalBase == 0m) return;

        var baseAmount = DocumentDiscount.BaseAmount(
            _items.Sum(i => i.LineTotal), _items.Sum(i => i.TaxAmount), original.ApplyDiscountOn);
        AdditionalDiscountPercentage = original.AdditionalDiscountPercentage;
        ApplyDiscountOn = original.ApplyDiscountOn;
        DiscountAmount = Math.Round(
            baseAmount * original.DiscountAmount / originalBase, 2, MidpointRounding.AwayFromZero);
        RecalculateTotals();
    }

    /// <summary>
    /// Share of a row's price left after the document discount. Received stock is valued at this
    /// net rate (ERPNext: item.net_rate), so stock and ledger carry the same cost.
    /// </summary>
    public decimal GetNetRateFactor()
    {
        var gross = _items.Sum(i => i.LineTotal);
        return DiscountAmount != 0m && gross != 0m ? NetTotal / gross : 1m;
    }

    private void RecalculateTotals()
    {
        (NetTotal, TaxAmount) = DocumentDiscount.Apply(
            _items.Sum(i => i.LineTotal), _items.Sum(i => i.TaxAmount), DiscountAmount, ApplyDiscountOn);
        GrandTotal = NetTotal + TaxAmount;
        BaseNetTotal = NetTotal * ExchangeRate;
        BaseTaxAmount = TaxAmount * ExchangeRate;
        BaseGrandTotal = GrandTotal * ExchangeRate;
    }
}

// Domain Events
public record PurchaseInvoiceSubmittedEvent(PurchaseInvoice Invoice);
public record PurchaseInvoicePostedEvent(PurchaseInvoice Invoice);
public record PurchaseInvoiceCancelledEvent(PurchaseInvoice Invoice);
