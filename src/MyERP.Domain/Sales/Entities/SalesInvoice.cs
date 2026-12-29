using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting.DomainServices;
using MyERP.Core;
using MyERP.Tax;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// Sales Invoice — core transactional document.
/// Maps to ERPNext accounts/doctype/sales_invoice.
/// Implements IAccountableDocument for automatic GL posting via AccountingRuleEngine.
/// </summary>
public class SalesInvoice : FullAuditedAggregateRoot<Guid>, IMultiTenant, IAccountableDocument, IAmendable
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid? BranchId { get; set; }

    public string InvoiceNumber { get; set; } = null!;
    public DateTime IssueDate { get; set; }
    public DateTime? DueDate { get; set; }

    /// <summary>Customer's PO reference number.</summary>
    public string? CustomerPoNumber { get; set; }

    /// <summary>Billing period start date (for recurring billing / service periods).</summary>
    public DateTime? FromDate { get; set; }

    /// <summary>Billing period end date (for recurring billing / service periods).</summary>
    public DateTime? ToDate { get; set; }

    // Customer
    public Guid CustomerId { get; set; }

    /// <summary>Supplier TIN (company's TIN) — for LHDN e-Invoice.</summary>
    public string? SupplierTin { get; set; }

    /// <summary>Buyer TIN (customer's TIN) — for LHDN e-Invoice.</summary>
    public string? BuyerTin { get; set; }

    // Amounts
    public string CurrencyCode { get; set; } = "MYR";
    public decimal ExchangeRate { get; set; } = 1m;

    /// <summary>Selling Price List — defaults from Customer.DefaultPriceListId, overridable per invoice.</summary>
    public Guid? PriceListId { get; set; }

    public decimal NetTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal AmountPaid { get; set; }
    public decimal ChangeAmount { get; set; }
    public decimal BaseChangeAmount { get; set; }
    /// <summary>
    /// Outstanding amount = GrandTotal - AmountPaid - WriteOffAmount - TotalAdvance - LoyaltyRedemptionAmount.
    /// Per ERPNext: outstanding_amount considers advances, write-offs, and redeemed loyalty amount.
    /// </summary>
    public decimal OutstandingAmount => GrandTotal - AmountPaid - WriteOffAmount - TotalAdvance - LoyaltyRedemptionAmount;

    // Discount on grand total
    /// <summary>Additional discount percentage applied on net total.</summary>
    public decimal AdditionalDiscountPercentage { get; set; }
    /// <summary>Fixed discount amount (mutually exclusive with percentage).</summary>
    public decimal DiscountAmount { get; set; }

    /// <summary>"GrandTotal" (default) or "NetTotal" — the total the discount refers to.</summary>
    public string? ApplyDiscountOn { get; set; }

    // Base (company) currency amounts
    public decimal BaseNetTotal { get; set; }
    public decimal BaseTaxAmount { get; set; }
    public decimal BaseGrandTotal { get; set; }
    public decimal BaseOutstandingAmount => BaseGrandTotal - ((AmountPaid + WriteOffAmount + TotalAdvance + LoyaltyRedemptionAmount) * ExchangeRate);

    /// <summary>If true, this is an opening balance entry (for go-live migration). Bypasses payment terms.</summary>
    public bool IsOpening { get; set; }

    /// <summary>Receivable account (debit_to). Must match original on credit notes.</summary>
    public Guid DebitToAccountId { get; set; }

    /// <summary>Payment terms template for auto-generating due dates.</summary>
    public Guid? PaymentTermsTemplateId { get; set; }

    /// <summary>Source Subscription ID when generated from recurring subscription billing.</summary>
    public Guid? SubscriptionId { get; set; }

    /// <summary>Billing address (auto-resolved from Customer on create).</summary>
    public Guid? BillingAddressId { get; set; }

    /// <summary>Shipping address (auto-resolved from Customer on create).</summary>
    public Guid? ShippingAddressId { get; set; }

    /// <summary>Billing contact person (Contact ID).</summary>
    public Guid? ContactPersonId { get; set; }

    /// <summary>Shipping contact person (Contact ID) per ERPNext PR #58159.</summary>
    public Guid? ShippingContactPersonId { get; set; }

    /// <summary>Sales partner linked to this invoice for commission tracking.</summary>
    public Guid? SalesPartnerId { get; set; }

    /// <summary>Commission rate percentage for the sales partner.</summary>
    public decimal CommissionRate { get; set; }

    /// <summary>Total commission amount for the sales partner.</summary>
    public decimal TotalCommission { get; set; }

    /// <summary>If true, this is a return (credit note).</summary>
    public bool IsReturn { get; set; }

    /// <summary>
    /// If true, this is a debit note (increases customer balance, supplementary billing/penalty).
    /// Per ERPNext: cannot update stock (financial-only), mutually exclusive with IsReturn.
    /// </summary>
    public bool IsDebitNote { get; set; }

    /// <summary>
    /// If true and IsReturn=true, this is a return refund (LHDN Document Type Code 04 : Refund Note).
    /// Per MyInvois PR #37d716d / original.py.
    /// </summary>
    public bool IsReturnRefund { get; set; }

    /// <summary>If true, stock movements are created on submit (direct sales without DN).</summary>
    public bool UpdateStock { get; set; }

    /// <summary>Warehouse for stock deduction when UpdateStock=true.</summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>Original invoice this return is against.</summary>
    public Guid? ReturnAgainstId { get; set; }

    /// <summary>
    /// For Credit/Debit Notes when the original invoice was created outside the system
    /// (e.g. legacy system or pre-e-invoice migration). Maps to LHDN BillingReference cbc:ID.
    /// </summary>
    public string? OriginalInvoiceNumber { get; set; }

    /// <summary>
    /// For Credit/Debit Notes when the original invoice was created outside the system.
    /// Maps to LHDN BillingReference cbc:UUID.
    /// </summary>
    public string? OriginalInvoiceUuid { get; set; }

    /// <summary>
    /// Reciprocal of PurchaseInvoice.InterCompanyInvoiceId — the Purchase Invoice auto-created
    /// in the target company from this Sales Invoice (or vice versa). Enables the cancellation
    /// cascade: cancelling either side cancels the other.
    /// </summary>
    public Guid? InterCompanyPurchaseInvoiceId { get; set; }

    /// <summary>Link to the Delivery Note that triggered this credit note (return flow).</summary>
    public Guid? DeliveryNoteId { get; set; }

    /// <summary>
    /// When IsReturn=true, whether this return invoice updates the billed amount and quantity
    /// in the linked Sales Order. Defaults to true. Maps to ERPNext update_billed_amount_in_sales_order.
    /// (PR #59947 / commit c706da2899)
    /// </summary>
    public bool UpdateBilledAmountInSalesOrder { get; set; } = true;

    // Amendment (cancel-and-amend workflow)
    /// <summary>Reference to the cancelled invoice this was amended from.</summary>
    public Guid? AmendedFromId { get; set; }
    /// <summary>Amendment index (0 = original, 1+ = amendments).</summary>
    public int AmendmentIndex { get; set; }

    // Workflow
    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    // LHDN e-Invoice fields
    public EInvoiceDocumentType? EInvoiceDocType { get; set; }
    public EInvoiceStatus EInvoiceStatus { get; set; } = EInvoiceStatus.NotSubmitted;
    public string? LhdnUuid { get; set; }
    public string? LhdnLongId { get; set; }
    public DateTime? LhdnValidationDate { get; set; }
    public string? QrCodeUrl { get; set; }
    public Guid? LhdnSubmissionId { get; set; }
    public DateTime? LhdnSubmittedAt { get; set; }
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
    /// <summary>Coupon code applied at creation — persisted so cancellation can reverse the usage count.</summary>
    public string? CouponCode { get; set; }

    /// <summary>Link to project for timesheet-based billing.</summary>
    public Guid? ProjectId { get; set; }

    /// <summary>
    /// If this is a POS invoice, the consolidated Sales Invoice it was merged into.
    /// Set during POS Closing to prevent re-consolidation.
    /// </summary>
    public Guid? ConsolidatedSalesInvoiceId { get; set; }

    /// <summary>If true, this is a POS invoice created during a POS session.</summary>
    public bool IsPos { get; set; }

    /// <summary>
    /// If true, this invoice is a consolidated summary generated by POS Closing / merge log.
    /// Returns cannot be created directly against consolidated invoices (ERPNext PR #47251 / commit 483c4a3271).
    /// </summary>
    public bool IsConsolidated { get; set; }

    /// <summary>
    /// True for documents created by LHDN B2C consolidation (<c>consolidate_invoice.py</c>): the consolidated
    /// e-Invoice and the separate e-Invoices for lines above RM 10,000. The original invoices already carry the
    /// revenue and receivable, so these exist only to be submitted to LHDN and never reach the ledger.
    /// Unlike <see cref="IsConsolidated"/> this is never taken from client input.
    /// </summary>
    public bool IsEInvoiceOnly { get; private set; }

    /// <summary>
    /// Submits this document for LHDN only: fully settled, so it holds no receivable, and never postable.
    /// </summary>
    public void SubmitAsEInvoiceOnly()
    {
        IsEInvoiceOnly = true;
        AmountPaid = GrandTotal;
        Submit();
    }

    /// <summary>
    /// Checks whether batch validation is required for this sales invoice.
    /// Per ERPNext PR #65127 (commits 260f861238, 5fd78f5a90, b3c2658f7f):
    /// - An invoice without UpdateStock moves no stock, so its batches were checked when they moved (e.g. Delivery Note).
    /// - A consolidated invoice repeats POS Invoices whose batches were already checked when sold; a batch disabled
    ///   or expired before the closing must not block invoice submission.
    /// </summary>
    public bool IsBatchCheckNeeded => UpdateStock && !IsConsolidated;

    /// <summary>True while pledged into an active (Sanctioned/Disbursed) Invoice Discounting (ERPNext is_discounted).</summary>
    public bool IsDiscounted { get; set; }

    /// <summary>Linked POS Profile for POS invoices. Per ERPNext PR #46907 / commit 3de1b22480.</summary>
    public Guid? PosProfileId { get; set; }

    // Loyalty Points Redemption
    /// <summary>Loyalty points redeemed on this invoice (reduces grand total).</summary>
    public int LoyaltyPointsRedeemed { get; set; }

    /// <summary>Monetary value of redeemed loyalty points.</summary>
    public decimal LoyaltyRedemptionAmount { get; set; }

    /// <summary>
    /// Loyalty points earned from this invoice (calculated on submit).
    /// Per gotcha #333: eligible_amount = (grand_total - loyalty_amount) - returned_amount
    /// </summary>
    public int LoyaltyPointsEarned { get; set; }

    /// <summary>Linked loyalty program for this invoice's customer.</summary>
    public Guid? LoyaltyProgramId { get; set; }

    /// <summary>
    /// Cost center for GL posting. Per PR #57615: auto-filled from subscription plan or item defaults.
    /// Used by IAccountableDocument for AccountingRuleEngine GL entry assignment.
    /// </summary>
    public Guid? CostCenterId { get; set; }

    // Advance payment tracking — per ERPNext set_advances()
    /// <summary>Total advance payments allocated against this invoice.</summary>
    public decimal TotalAdvance { get; set; }

    /// <summary>Write-off amount (bad debt or rounding tolerance). Reduces outstanding without payment.</summary>
    public decimal WriteOffAmount { get; set; }

    /// <summary>Write-off GL account (expense account for bad debt posting).</summary>
    public Guid? WriteOffAccountId { get; set; }

    /// <summary>Write-off cost center for GL posting.</summary>
    public Guid? WriteOffCostCenterId { get; set; }

    // Rounded total — per ERPNext round_floats_in_doc()
    /// <summary>Grand total rounded to nearest whole number (configurable via Global Defaults).</summary>
    public decimal RoundedTotal { get; set; }

    /// <summary>Rounding adjustment = RoundedTotal - GrandTotal. Can be positive or negative.</summary>
    public decimal RoundingAdjustment { get; set; }

    /// <summary>
    /// Whether the invoice is overdue (past due date with outstanding balance).
    /// Per ERPNext: overdue detection is AMOUNT-based for payment schedules.
    /// </summary>
    public bool IsOverdue => Status == DocumentStatus.Posted
        && !IsReturn
        && OutstandingAmount > 0.01m
        && DueDate.HasValue
        && DueDate.Value.Date < DateTime.UtcNow.Date;

    /// <summary>Base currency rounded total.</summary>
    public decimal BaseRoundedTotal { get; set; }

    /// <summary>Base currency rounding adjustment.</summary>
    public decimal BaseRoundingAdjustment { get; set; }

    /// <summary>Whether rounding is disabled for this invoice (per company/global setting).</summary>
    public bool DisableRoundedTotal { get; set; }

    // Line items
    private readonly List<SalesInvoiceItem> _items = new();
    /// <summary>Rows in document order (Idx), since the database gives no ordering guarantee.</summary>
    public IReadOnlyList<SalesInvoiceItem> Items => _items.OrderBy(i => i.Idx).ThenBy(i => i.CreationTime).ToList();

    // IAccountableDocument implementation
    string IAccountableDocument.DocumentType => "SalesInvoice";
    Guid? IAccountableDocument.CustomerId => CustomerId;
    Guid? IAccountableDocument.SupplierId => null;
    DateTime IAccountableDocument.PostingDate => IssueDate;
    Guid? IAccountableDocument.CostCenterId => CostCenterId;
    string? IAccountableDocument.AgainstVoucherType => IsReturn && ReturnAgainstId.HasValue ? "SalesInvoice" : null;
    Guid? IAccountableDocument.AgainstVoucherId => IsReturn ? ReturnAgainstId : null;

    protected SalesInvoice() { }

    public SalesInvoice(Guid id, Guid companyId, Guid customerId, string invoiceNumber, DateTime issueDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        CustomerId = Check.NotDefaultOrNull<Guid>(customerId, nameof(customerId));
        InvoiceNumber = Check.NotNullOrWhiteSpace(invoiceNumber, nameof(invoiceNumber), SalesInvoiceConsts.MaxInvoiceNumberLength);
        IssueDate = issueDate;
        TenantId = tenantId;
    }

    public void AddItem(Guid itemId, string description, decimal quantity, decimal unitPrice, decimal taxAmount, string uom = "Unit")
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Check.NotDefaultOrNull<Guid>(itemId, nameof(itemId));

        // Normal invoices: qty must be positive. Returns (IsReturn=true): qty must be negative.
        if (!IsReturn && quantity <= 0)
            throw new ArgumentException("Quantity must be positive for non-return invoices.", nameof(quantity));
        if (IsReturn && quantity >= 0)
            throw new ArgumentException("Quantity must be negative for return invoices (credit notes).", nameof(quantity));

        var newItem = new SalesInvoiceItem(
            Guid.NewGuid(), Id, itemId, description, quantity, unitPrice, taxAmount, uom);
        newItem.Idx = _items.Count;
        _items.Add(newItem);

        RecalculateTotals();
    }

    private readonly List<SalesInvoicePayment> _payments = new();

    /// <summary>
    /// POS tenders by payment mode. Not auto-included: query it explicitly when shift
    /// reconciliation needs it, so ordinary invoice reads stay one join.
    /// </summary>
    public IReadOnlyList<SalesInvoicePayment> Payments => _payments.AsReadOnly();

    /// <summary>Records one POS tender row. Zero amounts are ignored.</summary>
    public void AddPayment(Guid? modeOfPaymentId, string modeName, string type, decimal amount)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (amount < 0m)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Payment amount for {modeName} cannot be negative.");
        if (amount == 0m)
            return;

        _payments.Add(new SalesInvoicePayment(Guid.NewGuid(), Id, modeOfPaymentId, modeName, type, amount)
        {
            Idx = _payments.Count,
        });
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
                .WithData("documentType", "Sales Invoice");

        // Per DO-NOT / gotcha #3826: update_stock cannot be enabled when items reference Delivery Notes (prevents double SLE)
        if (UpdateStock && _items.Any(i => i.DeliveryNoteItemId.HasValue))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot enable Update Stock when invoice contains items linked to Delivery Notes.");
        }

        // Clear stale deferred revenue fields on non-deferred items (ERPNext PR #57140)
        foreach (var item in _items.Where(i => !i.EnableDeferredRevenue))
        {
            item.ServiceStartDate = null;
            item.ServiceEndDate = null;
            item.ServiceStopDate = null;
            item.DeferredRevenueAccountId = null;
        }

        // Validate deferred revenue service dates (per ERPNext accounts/deferred_revenue.py, gotcha #1624)
        foreach (var item in _items.Where(i => i.EnableDeferredRevenue))
        {
            if (!item.ServiceStartDate.HasValue || !item.ServiceEndDate.HasValue)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Service Start Date and Service End Date are mandatory for deferred revenue items.");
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

        // Auto-correct conversion factor when UOM equals StockUOM (gotcha #6171)
        foreach (var item in _items)
        {
            if (!string.IsNullOrEmpty(item.Uom) && !string.IsNullOrEmpty(item.StockUom)
                && string.Equals(item.Uom, item.StockUom, StringComparison.OrdinalIgnoreCase)
                && item.ConversionFactor != 1.0m)
            {
                item.ConversionFactor = 1.0m;
            }
        }

        if (IsReturn && !_items.Any(i => i.Quantity < 0))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "At least one item must be entered with negative quantity in a return document.");
        }

        // Per ERPNext PR #63881 (commit be69fdba29): reject duplicate assets on non-return sales invoices
        ValidateFixedAssets();

        ValidateDebitNote();
        ValidateEInvoiceDocumentType();

        Status = DocumentStatus.Submitted;
        AddLocalEvent(new SalesInvoiceSubmittedEvent(this));
    }

    /// <summary>
    /// Validates fixed asset rows on the invoice.
    /// Per ERPNext PR #63881 (commit be69fdba29): rejects duplicate assets on non-return sales invoices.
    /// Returns can reference the same asset on multiple rows.
    /// </summary>
    public void ValidateFixedAssets()
    {
        if (IsReturn) return;

        var seenAssets = new HashSet<Guid>();
        for (var idx = 0; idx < _items.Count; idx++)
        {
            var item = _items[idx];
            if (item.IsFixedAsset && item.AssetId.HasValue)
            {
                if (!seenAssets.Add(item.AssetId.Value))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Row #{idx + 1}: Asset {item.AssetId.Value} is already added in another row");
                }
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
                .WithData("detail", "Sales Invoice cannot be both a Return and a Debit Note.");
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

        if (IsDebitNote && EInvoiceDocType != EInvoiceDocumentType.DebitNote)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "As per LHDN Regulation, choose the invoice type code as '03 : Debit Note'.");
        }

        if (IsReturn && !IsReturnRefund && EInvoiceDocType != EInvoiceDocumentType.CreditNote)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "As per LHDN Regulation, choose the invoice type code as '02 : Credit Note'.");
        }

        if (IsReturn && IsReturnRefund && EInvoiceDocType != EInvoiceDocumentType.RefundNote)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "As per LHDN Regulation, choose the invoice type code as '04 : Refund Note'.");
        }

        if (!IsReturn && !IsDebitNote && EInvoiceDocType is EInvoiceDocumentType.CreditNote or EInvoiceDocumentType.DebitNote or EInvoiceDocumentType.RefundNote)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Standard Sales Invoice cannot use Credit Note, Debit Note, or Refund Note e-Invoice document type.");
        }
    }

    public void Post()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (IsEInvoiceOnly)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceOnlyDocument)
                .WithData("invoiceNumber", InvoiceNumber);
        }

        Status = DocumentStatus.Posted;
        AddLocalEvent(new SalesInvoicePostedEvent(this));
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Posted && !(IsEInvoiceOnly && Status == DocumentStatus.Submitted))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (IsEInvoiceOnly)
            AmountPaid = 0m;

        Status = DocumentStatus.Cancelled;
        AddLocalEvent(new SalesInvoiceCancelledEvent(this));
    }

    /// <summary>
    /// Apply rounding to GrandTotal. Call after tax cascade.
    /// Per ERPNext: round_off_totals() uses Math.Round(GrandTotal, 0) when enabled.
    /// </summary>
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

    /// <summary>
    /// Record write-off amount against this invoice.
    /// Per ERPNext: write-off reduces outstanding without requiring payment.
    /// </summary>
    public void SetWriteOff(decimal amount, Guid? writeOffAccountId = null, Guid? writeOffCostCenterId = null)
    {
        if (amount < 0) throw new ArgumentException("Write-off amount cannot be negative.", nameof(amount));
        if (amount > OutstandingAmount + WriteOffAmount) // can increase existing write-off
            throw new ArgumentException("Write-off amount exceeds outstanding.", nameof(amount));

        WriteOffAmount = amount;
        WriteOffAccountId = writeOffAccountId;
        WriteOffCostCenterId = writeOffCostCenterId;
    }

    /// <summary>
    /// Validates that the write-off amount does not exceed the invoice total by magnitude
    /// per ERPNext PR #72288 (<c>validate_write_off_amount</c>).
    /// Uses absolute values so return/credit notes with negative totals are validated symmetrically.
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

    /// <summary>
    /// Adjusts POS return payment refund rows so a partial POS return refunds the return total
    /// rather than the original full invoice amount per ERPNext PR #71709
    /// (<c>set_total_amount_to_default_mop</c>).
    /// When the invoice has a single paid row against an original return invoice, that row is updated
    /// in place to <c>totalAmountToPay</c>; otherwise the default mode of payment receives <c>totalAmountToPay</c>.
    /// </summary>
    public static List<(string ModeOfPayment, decimal Amount)> ResolvePosReturnPaymentRefund(
        decimal effectiveReturnTotal,
        decimal totalAdvanceInInvoiceCurrency,
        decimal writeOffAmount,
        IReadOnlyList<(string ModeOfPayment, decimal Amount)> payments,
        bool hasReturnAgainst,
        string defaultModeOfPayment,
        int precision = 2)
    {
        var result = payments.ToList();
        var totalAmountToPay = Math.Round(
            effectiveReturnTotal - totalAdvanceInInvoiceCurrency - writeOffAmount,
            precision,
            MidpointRounding.AwayFromZero);
        var totalPaidAmount = result.Sum(p => p.Amount);

        // Both return total and payment amounts are negative; a positive gap means payments over-refund.
        var pendingAmount = Math.Round(totalAmountToPay - totalPaidAmount, precision, MidpointRounding.AwayFromZero);
        if (pendingAmount <= 0m)
            return result;

        var paidIndices = result
            .Select((p, idx) => (p, idx))
            .Where(x => x.p.Amount != 0m)
            .Select(x => x.idx)
            .ToList();

        if (hasReturnAgainst && paidIndices.Count == 1)
        {
            var idx = paidIndices[0];
            result[idx] = (result[idx].ModeOfPayment, totalAmountToPay);
            return result;
        }

        var defaultIdx = result.FindIndex(p => string.Equals(p.ModeOfPayment, defaultModeOfPayment, StringComparison.OrdinalIgnoreCase));
        if (defaultIdx >= 0)
        {
            result[defaultIdx] = (result[defaultIdx].ModeOfPayment, totalAmountToPay);
        }
        else if (!string.IsNullOrWhiteSpace(defaultModeOfPayment))
        {
            result.Add((defaultModeOfPayment, totalAmountToPay));
        }

        return result;
    }

    /// <summary>
    /// Computes and applies the automatic write-off amount for the invoice's remaining outstanding balance.
    /// Per ERPNext commit f2219cf5b9 (write_off_outstanding_amount_automatically / calculate_write_off_amount):
    /// Resets WriteOffAmount to 0, computes outstanding using RoundedTotal when rounding is enabled
    /// (falling back to GrandTotal when DisableRoundedTotal is true or RoundedTotal is 0),
    /// and sets WriteOffAmount to that outstanding amount.
    /// </summary>
    public decimal ApplyAutomaticWriteOff(
        bool writeOffAutomatically,
        Guid? writeOffAccountId = null,
        Guid? writeOffCostCenterId = null,
        int precision = 2)
    {
        if (!writeOffAutomatically)
        {
            return WriteOffAmount;
        }

        WriteOffAmount = 0m;
        var effectiveTotal = (!DisableRoundedTotal && RoundedTotal != 0m)
            ? RoundedTotal
            : GrandTotal;
        var autoWriteOff = Math.Round(effectiveTotal - AmountPaid - TotalAdvance - LoyaltyRedemptionAmount, precision, MidpointRounding.AwayFromZero);
        WriteOffAmount = autoWriteOff;
        if (writeOffAccountId.HasValue)
            WriteOffAccountId = writeOffAccountId;
        if (writeOffCostCenterId.HasValue)
            WriteOffCostCenterId = writeOffCostCenterId;

        return WriteOffAmount;
    }

    /// <summary>
    /// Computes the POS/cash change amount on the invoice per ERPNext commit 0548448122 &amp; PR #62493
    /// (<c>calculate_change_amount</c>):
    /// When <paramref name="keepChangeAmount"/> is true and a cash payment is present (e.g. consolidated
    /// POS invoice carrying summed change amounts), preserves existing <see cref="ChangeAmount"/> unchanged.
    /// Otherwise uses RoundedTotal when rounding is enabled (falling back to GrandTotal when DisableRoundedTotal is true
    /// or RoundedTotal is 0) and sets ChangeAmount = Math.Round(AmountPaid - effectiveTotal, precision).
    /// </summary>
    public decimal CalculateChangeAmount(bool hasCashPayment = true, int precision = 2, bool keepChangeAmount = false)
    {
        if (keepChangeAmount && hasCashPayment)
        {
            return ChangeAmount;
        }

        ChangeAmount = 0m;
        BaseChangeAmount = 0m;

        var effectiveTotal = (!DisableRoundedTotal && RoundedTotal != 0m)
            ? RoundedTotal
            : GrandTotal;

        if (IsPos && AmountPaid > effectiveTotal && hasCashPayment)
        {
            ChangeAmount = Math.Round(AmountPaid - effectiveTotal, precision, MidpointRounding.AwayFromZero);
            BaseChangeAmount = Math.Round(ChangeAmount * ExchangeRate, precision, MidpointRounding.AwayFromZero);
        }

        return ChangeAmount;
    }

    /// <summary>
    /// Validates POS change adjustment (change kept by the store or extra change given) and its P&amp;L
    /// account per ERPNext commits 6bf30016a0, caefe53127, 133fd89762, and f0a9603313
    /// (<c>SalesInvoice.validate_change_adjustment</c>):
    /// - Only allowed on cash non-return POS invoices where paid + write-off exceeds grand total.
    /// - Cannot exceed the excess paid over grand total (unless <paramref name="keepChangeAmount"/> is true
    ///   for a consolidated invoice carrying already-validated POS invoice adjustments).
    /// - Account must be an active, non-group Profit &amp; Loss account belonging to the invoice's company
    ///   in either the company currency or the invoice currency.
    /// </summary>
    public (decimal ChangeAdjustment, decimal BaseChangeAdjustment) ValidatePosChangeAdjustment(
        decimal changeAdjustment,
        bool hasCashPayment,
        PosChangeAdjustmentAccountInfo? account,
        string companyCurrency,
        bool keepChangeAmount = false,
        int precision = 2)
    {
        var roundedAdjustment = Math.Round(changeAdjustment, precision, MidpointRounding.AwayFromZero);
        if (roundedAdjustment == 0m)
        {
            return (0m, 0m);
        }

        if (!IsPos || IsReturn || !hasCashPayment)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Change Adjustment can only be set on a POS invoice paid in cash.");
        }

        var effectiveTotal = (!DisableRoundedTotal && RoundedTotal != 0m) ? RoundedTotal : GrandTotal;
        if (!keepChangeAmount)
        {
            var excessPaid = Math.Round(AmountPaid + WriteOffAmount - effectiveTotal, precision, MidpointRounding.AwayFromZero);
            if (excessPaid <= 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Change Adjustment can only be set when the Paid Amount is more than the Grand Total.");
            }

            if (roundedAdjustment > excessPaid)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("changeAdjustment", roundedAdjustment)
                    .WithData("excessPaid", excessPaid)
                    .WithData("detail", $"Change Adjustment cannot be more than {excessPaid:F2}, the amount paid over the Grand Total.");
            }
        }

        if (account == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please set the Change Adjustment Account.");
        }

        if (account.CompanyId != CompanyId || account.IsGroup || !account.IsProfitAndLoss)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Change Adjustment Account {account.AccountName} must be a non-group Profit and Loss account for this company.");
        }

        if (account.IsDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Change Adjustment Account {account.AccountName} is disabled.");
        }

        if (!string.IsNullOrWhiteSpace(account.CurrencyCode)
            && !string.Equals(account.CurrencyCode, companyCurrency, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(account.CurrencyCode, CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("accountCurrency", account.CurrencyCode)
                .WithData("invoiceCurrency", CurrencyCode)
                .WithData("companyCurrency", companyCurrency)
                .WithData("detail", $"Change Adjustment Account currency ({account.CurrencyCode}) must match company ({companyCurrency}) or invoice ({CurrencyCode}) currency.");
        }

        var rate = ExchangeRate > 0m ? ExchangeRate : 1m;
        var baseAdjustment = Math.Round(roundedAdjustment * rate, precision, MidpointRounding.AwayFromZero);
        return (roundedAdjustment, baseAdjustment);
    }

    /// <summary>
    /// Computes POS change amount accounting for write-off and change adjustment
    /// per ERPNext commits 6bf30016a0, caefe53127, and f5535ffbdc (<c>calculate_change_amount</c>).
    /// </summary>
    public decimal CalculatePosChangeWithAdjustment(
        decimal changeAdjustment,
        bool hasCashPayment = true,
        int precision = 2)
    {
        ChangeAmount = 0m;
        BaseChangeAmount = 0m;

        var effectiveTotal = (!DisableRoundedTotal && RoundedTotal != 0m) ? RoundedTotal : GrandTotal;
        var availablePool = Math.Round(AmountPaid + WriteOffAmount, precision, MidpointRounding.AwayFromZero);

        if (IsPos && !IsReturn && hasCashPayment && availablePool > Math.Round(effectiveTotal, precision, MidpointRounding.AwayFromZero))
        {
            var roundedAdj = Math.Round(changeAdjustment, precision, MidpointRounding.AwayFromZero);
            var rate = ExchangeRate > 0m ? ExchangeRate : 1m;
            var baseAdj = Math.Round(roundedAdj * rate, precision, MidpointRounding.AwayFromZero);
            ChangeAmount = Math.Round(AmountPaid + WriteOffAmount - effectiveTotal - roundedAdj, precision, MidpointRounding.AwayFromZero);
            BaseChangeAmount = Math.Round((AmountPaid + WriteOffAmount - effectiveTotal) * rate - baseAdj, precision, MidpointRounding.AwayFromZero);
        }

        return ChangeAmount;
    }

    /// <summary>
    /// Computes the receivable credit settled by a POS invoice in Sales Register / payment reports
    /// per ERPNext commit a319b8b3f5 (<c>sales_register.py: get_in_invoice_receivable_credit</c>):
    /// excludes <paramref name="baseChangeAdjustment"/> (change kept by store or extra change given)
    /// because it does not settle the invoice receivable.
    /// </summary>
    public static decimal CalculatePosReceivableCredit(
        bool isPos,
        decimal loyaltyAmount,
        decimal basePaidAmount,
        decimal baseChangeAmount,
        decimal baseChangeAdjustment,
        decimal baseWriteOffAmount,
        int precision = 2)
    {
        var credit = loyaltyAmount;
        if (isPos)
        {
            credit += basePaidAmount - baseChangeAmount - baseChangeAdjustment + baseWriteOffAmount;
        }

        return Math.Round(credit, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the net paid amount reported for a POS invoice in payment period reports
    /// per ERPNext commit a319b8b3f5 (<c>payment_period_based_on_invoice_date.py</c>):
    /// <c>base_paid_amount - base_change_amount - base_change_adjustment</c>.
    /// </summary>
    public static decimal CalculatePosPaidInvoiceReportAmount(
        decimal basePaidAmount,
        decimal baseChangeAmount,
        decimal baseChangeAdjustment,
        int precision = 2)
    {
        return Math.Round(basePaidAmount - baseChangeAmount - baseChangeAdjustment, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Validates whether split POS payment amounts match the invoice's effective total to pay
    /// per ERPNext commit 7b255d1b94 (pos_payment.js):
    /// Rounds the sum of payment amounts to currency precision before comparing with the invoice total
    /// so IEEE-754 floating-point drift on negative/split return tenders (e.g. -18.59 + -50.00) does not
    /// trigger a false difference.
    /// </summary>
    public bool IsPosReturnSplitPaymentBalanced(IEnumerable<decimal> paymentAmounts, int precision = 2)
    {
        var effectiveTotal = (!DisableRoundedTotal && RoundedTotal != 0m)
            ? RoundedTotal
            : GrandTotal;
        var paidSum = Math.Round((paymentAmounts ?? Enumerable.Empty<decimal>()).Sum(), precision, MidpointRounding.AwayFromZero);
        var expectedTotal = Math.Round(effectiveTotal, precision, MidpointRounding.AwayFromZero);
        return Math.Abs(paidSum - expectedTotal) == 0m;
    }

    /// <summary>
    /// Record advance payment allocation against this invoice.
    /// Per ERPNext: set_advances() links unreconciled advances.
    /// </summary>
    public void SetTotalAdvance(decimal amount)
    {
        if (amount < 0) throw new ArgumentException("Advance amount cannot be negative.", nameof(amount));
        TotalAdvance = amount;
    }

    /// <summary>
    /// Ensures <see cref="IsConsolidated"/> is trusted only when set by the POS merge/consolidation flow
    /// per ERPNext commits b81f5e5630 and 2a8c73991c (<c>sales_invoice.py</c>, <c>selling_controller.py</c>, <c>taxes_and_totals.py</c>).
    /// Untrusted payload <c>is_consolidated</c> flags are cleared so they cannot bypass blocked-customer checks,
    /// item amount calculations, tax template validation, or payment mode validation.
    /// </summary>
    public void EnforceTrustedPosConsolidationFlag(bool isTrustedPosMergeConsolidation)
    {
        if (!isTrustedPosMergeConsolidation)
        {
            IsConsolidated = false;
        }
    }

    /// <summary>
    /// Validates that <paramref name="commissionRate"/> is between 0 and 100 (inclusive), clamping
    /// out-of-range values to 0 or 100 and throwing a validation exception per ERPNext commit bd5cac782d (<c>sales_common.js</c>).
    /// </summary>
    public void SetAndValidateCommissionRate(decimal commissionRate)
    {
        if (commissionRate < 0m || commissionRate > 100m)
        {
            CommissionRate = commissionRate < 0m ? 0m : 100m;
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Commission Rate must be between 0 and 100");
        }

        CommissionRate = commissionRate;
    }

    /// <summary>
    /// Computes POS return <c>PaidAmount</c> and per-payment-row refund amounts excluding
    /// <paramref name="sourceChangeAmount"/> (change was already handed back to the customer on the
    /// original invoice and must not be refunded again)
    /// per ERPNext PR #65348 (<c>sales_and_purchase_return.py: make_return_doc</c>).
    /// </summary>
    public static (decimal ReturnPaidAmount, IReadOnlyList<(int RowIdx, decimal RefundAmount, decimal RefundBaseAmount)> ReturnPayments)
        CalculatePosReturnPaymentRefunds(
            decimal sourcePaidAmount,
            decimal sourceChangeAmount,
            decimal conversionRate,
            IEnumerable<(int RowIdx, decimal Amount, decimal ChangeAllocated)>? sourcePayments,
            int precision = 2)
    {
        var fxRate = conversionRate > 0m ? conversionRate : 1m;
        var returnPaidAmount = Math.Round(sourceChangeAmount - sourcePaidAmount, precision, MidpointRounding.AwayFromZero);

        var refunds = new List<(int RowIdx, decimal RefundAmount, decimal RefundBaseAmount)>();
        if (sourcePayments != null)
        {
            foreach (var row in sourcePayments)
            {
                var netPaid = Math.Round(row.Amount - row.ChangeAllocated, precision, MidpointRounding.AwayFromZero);
                var netBasePaid = Math.Round(netPaid * fxRate, precision, MidpointRounding.AwayFromZero);
                refunds.Add((row.RowIdx, -netPaid, -netBasePaid));
            }
        }

        return (returnPaidAmount, refunds);
    }

    /// <summary>
    /// Adjusts payment refund rows on a POS Sales Invoice return when existing payment rows refund more than
    /// the return's net payable total (e.g. partial POS return) per ERPNext PR #71709 (commit <c>8bcc3ea302</c>,
    /// <c>calculate_taxes_and_totals.set_total_amount_to_default_mop</c>):
    /// - Converts <paramref name="totalAdvance"/> from party account currency into invoice currency when they differ.
    /// - When <c>pendingAmount = totalAmountToPay - totalPaidAmount &gt; 0</c> (both negative on a return):
    ///   - If linked to <paramref name="returnAgainstId"/> and paid via a single non-zero payment mode, sets that
    ///     mode's amount to <c>totalAmountToPay</c>.
    ///   - Otherwise replaces the payment rows with the <paramref name="defaultModeOfPayment"/> at <c>totalAmountToPay</c>
    ///     (not <c>pendingAmount</c>).
    /// </summary>
    public static IReadOnlyList<(string ModeOfPayment, decimal Amount, bool IsDefault)> ResolvePosReturnDefaultModeOfPayment(
        decimal effectiveGrandTotal,
        decimal totalAdvance,
        decimal writeOffAmount,
        string? partyAccountCurrency,
        string? invoiceCurrency,
        decimal conversionRate,
        Guid? returnAgainstId,
        string? defaultModeOfPayment,
        IReadOnlyList<(string ModeOfPayment, decimal Amount, bool IsDefault)>? currentPayments,
        int precision = 2)
    {
        var payments = (currentPayments ?? Array.Empty<(string, decimal, bool)>()).ToList();

        var sameCurrency = string.Equals(
            partyAccountCurrency?.Trim(),
            invoiceCurrency?.Trim(),
            StringComparison.OrdinalIgnoreCase);
        var fxRate = conversionRate > 0m ? conversionRate : 1m;
        var advanceInInvoiceCurrency = sameCurrency ? totalAdvance : (totalAdvance / fxRate);

        var totalAmountToPay = Math.Round(
            effectiveGrandTotal - advanceInInvoiceCurrency - writeOffAmount,
            precision,
            MidpointRounding.AwayFromZero);

        var totalPaidAmount = payments.Sum(p => p.Amount);
        var pendingAmount = Math.Round(totalAmountToPay - totalPaidAmount, precision, MidpointRounding.AwayFromZero);

        if (pendingAmount <= 0m)
        {
            return payments;
        }

        var nonZeroIndices = payments
            .Select((p, idx) => (p, idx))
            .Where(x => x.p.Amount != 0m)
            .Select(x => x.idx)
            .ToList();

        if (returnAgainstId.HasValue && returnAgainstId.Value != Guid.Empty && nonZeroIndices.Count == 1)
        {
            var idx = nonZeroIndices[0];
            var existing = payments[idx];
            payments[idx] = (existing.ModeOfPayment, totalAmountToPay, existing.IsDefault);
            return payments;
        }

        if (!string.IsNullOrWhiteSpace(defaultModeOfPayment))
        {
            return new List<(string ModeOfPayment, decimal Amount, bool IsDefault)>
            {
                (defaultModeOfPayment.Trim(), totalAmountToPay, true)
            };
        }

        return payments;
    }

    /// <summary>
    /// Computes POS/Sales Invoice <c>OutstandingAmount</c> using <c>changeAmount</c> in the party's
    /// receivable account currency (<paramref name="changeAmount"/> when party account currency matches
    /// invoice currency, else <paramref name="baseChangeAmount"/>) instead of multiplying by conversion rate.
    /// Per ERPNext PR #69372 (<c>taxes_and_totals.js: calculate_outstanding_amount</c>).
    /// </summary>
    public static decimal CalculatePosOutstandingAmountInReceivableCurrency(
        decimal totalAmountToPay,
        decimal paidAmount,
        decimal basePaidAmount,
        decimal changeAmount,
        decimal baseChangeAmount,
        string? partyAccountCurrency,
        string? invoiceCurrency,
        int precision = 2)
    {
        var inPartyCurrency = string.Equals(partyAccountCurrency, invoiceCurrency, StringComparison.OrdinalIgnoreCase);
        var effectivePaid = inPartyCurrency ? paidAmount : basePaidAmount;
        var effectiveChange = inPartyCurrency ? changeAmount : baseChangeAmount;
        return Math.Round(totalAmountToPay - effectivePaid + effectiveChange, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes default POS payment target after loyalty redemption: <paramref name="loyaltyAmountInCompanyCurrency"/>
    /// is stored in company currency, so it is converted to invoice currency (<c>/ conversionRate</c>)
    /// when <paramref name="partyAccountCurrency"/> matches <paramref name="invoiceCurrency"/>.
    /// Per ERPNext PR #69371 (<c>taxes_and_totals.js: calculate_outstanding_amount</c>).
    /// </summary>
    public static decimal CalculatePosDefaultPaymentTargetWithLoyalty(
        decimal totalAmountToPay,
        bool redeemLoyaltyPoints,
        decimal loyaltyAmountInCompanyCurrency,
        decimal conversionRate,
        string? partyAccountCurrency,
        string? invoiceCurrency,
        int precision = 2)
    {
        if (!redeemLoyaltyPoints || loyaltyAmountInCompanyCurrency == 0m)
        {
            return totalAmountToPay;
        }

        var inPartyCurrency = string.Equals(partyAccountCurrency, invoiceCurrency, StringComparison.OrdinalIgnoreCase);
        var fxRate = conversionRate > 0m ? conversionRate : 1m;
        var loyaltyAmount = inPartyCurrency
            ? loyaltyAmountInCompanyCurrency / fxRate
            : loyaltyAmountInCompanyCurrency;

        return Math.Round(totalAmountToPay - loyaltyAmount, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes POS payment GL posting amounts and whether separate change GL entries must be posted
    /// (ERPNext PR #71548: <c>SalesInvoiceGLComposer.make_pos_gl_entries</c> + <c>get_payment_to_net_change_from</c>).
    /// When <paramref name="postChangeGlEntries"/> is false, nets <paramref name="baseChangeAmount"/> off
    /// the first payment whose account equals <paramref name="accountForChangeAmountId"/> without mutating
    /// the input payment row; if no payment matches that account, falls back to emitting separate change GL entries.
    /// </summary>
    public static PosPaymentGlNettingResult ResolvePosPaymentGlNetting(
        IReadOnlyList<PosPaymentGlRowInput> payments,
        Guid? accountForChangeAmountId,
        decimal baseChangeAmount,
        bool postChangeGlEntries)
    {
        if (payments == null || payments.Count == 0)
        {
            return new PosPaymentGlNettingResult(
                Array.Empty<PosPaymentGlPostedRow>(),
                EmitSeparateChangeGlEntries: baseChangeAmount != 0m);
        }

        int changePaymentIndex = -1;
        if (!postChangeGlEntries && accountForChangeAmountId.HasValue)
        {
            for (int i = 0; i < payments.Count; i++)
            {
                if (payments[i].AccountId == accountForChangeAmountId.Value)
                {
                    changePaymentIndex = i;
                    break;
                }
            }
        }

        var posted = new List<PosPaymentGlPostedRow>(payments.Count);
        for (int i = 0; i < payments.Count; i++)
        {
            var payment = payments[i];
            var effectiveBaseAmount = i == changePaymentIndex
                ? payment.BaseAmount - baseChangeAmount
                : payment.BaseAmount;

            if (effectiveBaseAmount != 0m)
            {
                posted.Add(new PosPaymentGlPostedRow(
                    payment.AccountId,
                    effectiveBaseAmount,
                    payment.TransactionAmount));
            }
        }

        var emitSeparateChangeGl = changePaymentIndex < 0 && baseChangeAmount != 0m;
        return new PosPaymentGlNettingResult(posted, emitSeparateChangeGl);
    }

    /// <summary>
    /// Returns true when a Sales Invoice is a rate-adjustment Debit Note whose SO/DN item links must
    /// be cleared on validate so it does not re-bill linked orders or delivery notes
    /// (ERPNext PR #71241: <c>SalesInvoice.unlink_rate_adjustment_from_orders</c>).
    /// </summary>
    public static bool ShouldUnlinkRateAdjustmentFromOrders(bool isDebitNote, bool isReturn) =>
        isDebitNote && !isReturn;

    /// <summary>
    /// Returns whether a Delivery Note may be generated from a Sales Invoice
    /// (ERPNext PR #71241: <c>sales_invoice/mapper.py:make_delivery_note</c>):
    /// requires a submitted invoice with <c>UpdateStock == false</c> and <c>IsDebitNote == false</c>.
    /// </summary>
    public static bool CanCreateDeliveryNoteFromInvoice(bool isSubmitted, bool updateStock, bool isDebitNote) =>
        isSubmitted && !updateStock && !isDebitNote;

    /// <summary>
    /// Rejects drop-shipping items on Sales Invoices and POS Invoices that update stock
    /// per ERPNext PR #70641 (<c>POSInvoice.validate</c> calling <c>SalesInvoice.validate_dropship_item</c>):
    /// when <paramref name="updateStock"/> or <paramref name="isPos"/> is true, drop-ship items are forbidden.
    /// </summary>
    public static void ValidateDropshipItemsNotUpdatingStock(
        bool updateStock,
        bool isPos,
        bool hasDropshipItems)
    {
        if ((updateStock || isPos) && hasDropshipItems)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail",
                    "Stock cannot be updated because the invoice contains a drop shipping item. Please disable 'Update Stock' or remove the drop shipping item.");
        }
    }

    /// <summary>
    /// Computes and assigns <see cref="LoyaltyRedemptionAmount"/> (and <see cref="LoyaltyPointsRedeemed"/>)
    /// before invoice totals and outstanding amounts are calculated per ERPNext PR #71713
    /// (<c>SalesInvoice.set_loyalty_amount</c>, commit <c>65711a1198</c>).
    /// Skips consolidated invoices and invoices where loyalty redemption is disabled or zero points are redeemed.
    /// </summary>
    public decimal SetLoyaltyAmountBeforeTotals(
        bool redeemLoyaltyPoints,
        int loyaltyPointsToRedeem,
        decimal conversionFactor,
        decimal? exchangeRate = null,
        int precision = 2)
    {
        if (!redeemLoyaltyPoints || loyaltyPointsToRedeem <= 0 || IsConsolidated || conversionFactor <= 0m)
        {
            return LoyaltyRedemptionAmount;
        }

        var baseRedemption = loyaltyPointsToRedeem * conversionFactor;
        var fx = (exchangeRate ?? ExchangeRate) > 0m ? (exchangeRate ?? ExchangeRate) : 1m;
        LoyaltyPointsRedeemed = loyaltyPointsToRedeem;
        LoyaltyRedemptionAmount = Math.Round(baseRedemption / fx, precision, MidpointRounding.AwayFromZero);
        return LoyaltyRedemptionAmount;
    }

    /// <summary>
    /// Computes POS <c>paid_amount</c> and <c>base_paid_amount</c> including redeemed loyalty amount
    /// on both POS Invoices and POS-mode Sales Invoices per ERPNext PR #71711
    /// (<c>POSService.update_paid_amount</c>):
    /// adds <paramref name="baseLoyaltyAmount"/> to <c>base_paid_amount</c> and
    /// <c>baseLoyaltyAmount / conversionRate</c> to <c>paid_amount</c>, rounding both to precision.
    /// </summary>
    public static (decimal PaidAmount, decimal BasePaidAmount) CalculatePosPaidAmountsWithLoyalty(
        IEnumerable<decimal> paymentAmounts,
        bool redeemLoyaltyPoints,
        decimal baseLoyaltyAmount,
        decimal conversionRate = 1m,
        int precision = 2)
    {
        var fx = conversionRate > 0m ? conversionRate : 1m;
        decimal paidAmount = 0m;
        decimal basePaidAmount = 0m;

        if (paymentAmounts != null)
        {
            foreach (var amount in paymentAmounts)
            {
                var baseAmt = Math.Round(amount * fx, precision, MidpointRounding.AwayFromZero);
                paidAmount += amount;
                basePaidAmount += baseAmt;
            }
        }

        if (redeemLoyaltyPoints && baseLoyaltyAmount != 0m)
        {
            basePaidAmount += baseLoyaltyAmount;
            paidAmount += baseLoyaltyAmount / fx;
        }

        return (
            Math.Round(paidAmount, precision, MidpointRounding.AwayFromZero),
            Math.Round(basePaidAmount, precision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Clears stale <c>is_cash_or_non_trade_discount</c> when <paramref name="applyDiscountOn"/> is not
    /// <c>Grand Total</c> per ERPNext PR #71706 (<c>SalesInvoice.clear_stale_cash_discount</c>), because
    /// the UI hides the checkbox without unsetting it when discount basis moves to Net Total.
    /// </summary>
    public static bool ResolveCashOrNonTradeDiscountFlag(
        string? applyDiscountOn,
        bool isCashOrNonTradeDiscount)
    {
        if (!string.Equals(applyDiscountOn?.Trim(), "Grand Total", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return isCashOrNonTradeDiscount;
    }

    /// <summary>
    /// Returns true when an invoice should automatically allocate advances during validation
    /// per ERPNext PR #71708 (<c>AccountsController.should_allocate_advances</c>):
    /// applies only to Sales Invoice (when not POS) and Purchase Invoice (when not IsPaid).
    /// </summary>
    public static bool ShouldAllocateAdvancesAutomatically(
        string? docType,
        bool allocateAdvancesAutomatically,
        bool isPosOrPaid)
    {
        if (!allocateAdvancesAutomatically || isPosOrPaid || string.IsNullOrWhiteSpace(docType))
        {
            return false;
        }

        var normalized = docType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        return normalized.Equals("SalesInvoice", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("PurchaseInvoice", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Runs the two-pass advance-aware totals calculation per ERPNext PR #71708
    /// (<c>AccountsController.calculate_taxes_and_totals_with_advances</c>):
    /// clears stale advance rows from any prior save, computes fresh totals, allocates advances,
    /// and recalculates totals a second time only when fresh advances were allocated.
    /// </summary>
    public static void ExecuteAdvanceAwareTotalsCalculation(
        bool shouldAllocateAdvances,
        Action clearAdvances,
        Action calculateTotals,
        Func<bool> allocateAdvances)
    {
        if (!shouldAllocateAdvances)
        {
            calculateTotals();
            return;
        }

        clearAdvances();
        calculateTotals();
        if (allocateAdvances())
        {
            calculateTotals();
        }
    }

    /// <summary>
    /// Determines whether a Sales Invoice item row requires a linked Delivery Note when
    /// <c>IsDeliveryNoteRequired</c> is enabled per ERPNext PR #71440
    /// (<c>SalesInvoice.get_rows_without_delivery_note</c>):
    /// exempts Sales Order rows marked <paramref name="salesOrderRowSkipDelivery"/> OR
    /// <paramref name="salesOrderRowDeliveredBySupplier"/> (drop-ship items never reach a Delivery Note).
    /// </summary>
    public static bool DoesSalesInvoiceRowRequireDeliveryNote(
        bool isDeliveryNoteRequired,
        bool customerAllowsDeliveryNoteBypass,
        bool isUpdateStock,
        bool salesOrderRowSkipDelivery,
        bool salesOrderRowDeliveredBySupplier)
    {
        if (!isDeliveryNoteRequired || customerAllowsDeliveryNoteBypass || isUpdateStock)
        {
            return false;
        }

        return !salesOrderRowSkipDelivery && !salesOrderRowDeliveredBySupplier;
    }

    /// <summary>
    /// Validates mandatory Delivery Note linkage across Sales Invoice rows while exempting
    /// <c>SkipDelivery</c> and <c>DeliveredBySupplier</c> (drop-ship) Sales Order rows
    /// per ERPNext PR #71440.
    /// </summary>
    public static void ValidateMandatoryDeliveryNoteForRows(
        bool isDeliveryNoteRequired,
        bool customerAllowsDeliveryNoteBypass,
        bool isUpdateStock,
        IEnumerable<(string ItemCode, Guid? DeliveryNoteId, bool SalesOrderRowSkipDelivery, bool SalesOrderRowDeliveredBySupplier)>? rows)
    {
        if (!isDeliveryNoteRequired || customerAllowsDeliveryNoteBypass || isUpdateStock || rows == null)
        {
            return;
        }

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.ItemCode))
            {
                continue;
            }

            if (DoesSalesInvoiceRowRequireDeliveryNote(
                    isDeliveryNoteRequired,
                    customerAllowsDeliveryNoteBypass,
                    isUpdateStock,
                    row.SalesOrderRowSkipDelivery,
                    row.SalesOrderRowDeliveredBySupplier)
                && (!row.DeliveryNoteId.HasValue || row.DeliveryNoteId.Value == Guid.Empty))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemCode", row.ItemCode)
                    .WithData("detail", $"Delivery Note is mandatory for Item {row.ItemCode}.");
            }
        }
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
    public void InheritDocumentDiscount(SalesInvoice original)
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

    public void RecalculateTotals()
    {
        (NetTotal, TaxAmount) = DocumentDiscount.Apply(
            _items.Sum(i => i.LineTotal), _items.Sum(i => i.TaxAmount), DiscountAmount, ApplyDiscountOn);
        GrandTotal = NetTotal + TaxAmount;
        BaseNetTotal = NetTotal * ExchangeRate;
        BaseTaxAmount = TaxAmount * ExchangeRate;
        BaseGrandTotal = GrandTotal * ExchangeRate;
    }

    /// <summary>
    /// Filters invoice rows subject to billing overflow checks per ERPNext PR #62630
    /// (<c>status_updater.py</c>, <c>sales_invoice.py</c>, <c>purchase_invoice.py</c>):
    /// - For return invoices where <paramref name="updateBilledAmountInOrder"/> is false, skips all rows
    ///   (the return does not alter the order's billed amount).
    /// - For return invoices on save/submit (not cancel), validates only rows where <c>qty * rate &gt; 0</c>
    ///   (e.g., negative rate on negative qty adding to billing), using live <c>qty * rate</c>.
    /// </summary>
    public static List<T> FilterBillingOverflowRowsToValidate<T>(
        IReadOnlyList<T>? rows,
        Func<T, decimal> getQty,
        Func<T, decimal> getRate,
        bool isReturn,
        bool isCancelling,
        bool updateBilledAmountInOrder)
    {
        if (rows == null || rows.Count == 0)
        {
            return new List<T>();
        }

        if (!isReturn)
        {
            return rows.ToList();
        }

        if (!updateBilledAmountInOrder)
        {
            return new List<T>();
        }

        if (!isCancelling)
        {
            return rows.Where(r => (getQty(r) * getRate(r)) > 0m).ToList();
        }

        return rows.ToList();
    }

    /// <summary>
    /// Returns labels of mandatory POS fields missing on a POS document per ERPNext PR #61502
    /// (<c>sales_invoice/services/pos.py: validate_mandatory_pos_fields</c>):
    /// - Skips validation when <paramref name="configuredPosInvoiceType"/> does not match <paramref name="docType"/>
    ///   or when the document is a consolidated Sales Invoice.
    /// - Skips <c>Check</c> fields and fields absent on the document.
    /// - Strips HTML from text values while treating <c>Text Editor</c> values containing <c>&lt;img</c> as populated.
    /// </summary>
    public static List<string> FindMissingMandatoryPosFields(
        string? configuredPosInvoiceType,
        string? docType,
        bool isConsolidatedSalesInvoice,
        IEnumerable<PosMandatoryFieldSpec>? mandatoryFields,
        IReadOnlyDictionary<string, object?>? documentFieldValues)
    {
        var missing = new List<string>();
        var normConfigured = (configuredPosInvoiceType ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        var normDocType = (docType ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Trim();

        if (!string.Equals(normConfigured, normDocType, StringComparison.OrdinalIgnoreCase)
            || (string.Equals(normDocType, "SalesInvoice", StringComparison.OrdinalIgnoreCase) && isConsolidatedSalesInvoice)
            || mandatoryFields == null
            || documentFieldValues == null)
        {
            return missing;
        }

        foreach (var field in mandatoryFields)
        {
            if (string.Equals(field.FieldType?.Trim(), "Check", StringComparison.OrdinalIgnoreCase)
                || !documentFieldValues.TryGetValue(field.FieldName, out var rawValue))
            {
                continue;
            }

            var text = rawValue switch
            {
                null => string.Empty,
                System.Collections.ICollection col when col.Count == 0 => string.Empty,
                _ => rawValue.ToString() ?? string.Empty,
            };

            if (string.Equals(field.FieldType?.Trim(), "Text Editor", StringComparison.OrdinalIgnoreCase)
                && text.Contains("<img", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stripped = System.Text.RegularExpressions.Regex.Replace(text, "<.*?>", string.Empty).Trim();
            if (string.IsNullOrEmpty(stripped))
            {
                missing.Add(field.Label);
            }
        }

        return missing;
    }

    /// <summary>
    /// Blocks cancellation of a consolidated POS Invoice with an accurate blocking document reference
    /// per ERPNext PR #62561 (<c>pos_invoice.py: on_cancel</c>): references the linked POS Closing Entry
    /// when present, otherwise falls back to the consolidated Sales Invoice instead of indexing an empty list.
    /// </summary>
    public static void ValidateCanCancelConsolidatedPosInvoice(
        string? consolidatedInvoiceNumber,
        string? posClosingEntryNumber)
    {
        if (string.IsNullOrWhiteSpace(consolidatedInvoiceNumber))
        {
            return;
        }

        var detail = !string.IsNullOrWhiteSpace(posClosingEntryNumber)
            ? $"You need to cancel POS Closing Entry {posClosingEntryNumber} to be able to cancel this document."
            : $"You need to cancel Sales Invoice {consolidatedInvoiceNumber} to be able to cancel this document.";

        throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
            .WithData("consolidatedInvoice", consolidatedInvoiceNumber)
            .WithData("posClosingEntry", posClosingEntryNumber ?? string.Empty)
            .WithData("detail", detail);
    }

    /// <summary>
    /// Enforces mandatory POS Settings fields on POS Invoice / POS-created Sales Invoice submit
    /// per ERPNext PR #62495 (<c>sales_invoice/services/pos.py: validate_mandatory_pos_fields</c>).
    /// </summary>
    public static void ValidateMandatoryPosFields(
        string? posSettingsInvoiceType,
        string documentType,
        bool isConsolidatedSalesInvoice,
        IEnumerable<PosMandatoryFieldSpec>? mandatoryFields,
        IReadOnlyDictionary<string, object?>? documentFieldValues)
    {
        var missing = FindMissingMandatoryPosFields(
            posSettingsInvoiceType,
            documentType,
            isConsolidatedSalesInvoice,
            mandatoryFields,
            documentFieldValues);
        if (missing.Count == 0)
        {
            return;
        }

        var joined = string.Join(", ", missing);
        var detail = missing.Count > 1
            ? $"{joined} are mandatory in POS Settings"
            : $"{joined} is mandatory in POS Settings";

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("missingFields", joined)
            .WithData("detail", detail);
    }
}

public sealed record PosMandatoryFieldSpec(
    string FieldName,
    string Label,
    string FieldType = "Data");

public sealed record PosPaymentGlRowInput(Guid AccountId, decimal BaseAmount, decimal TransactionAmount);

public sealed record PosPaymentGlPostedRow(Guid AccountId, decimal EffectiveBaseAmount, decimal TransactionAmount);

public sealed record PosPaymentGlNettingResult(
    IReadOnlyList<PosPaymentGlPostedRow> PaymentEntries,
    bool EmitSeparateChangeGlEntries);

public sealed record PosChangeAdjustmentAccountInfo(
    Guid AccountId,
    string AccountName,
    Guid CompanyId,
    bool IsGroup,
    bool IsProfitAndLoss,
    bool IsDisabled,
    string? CurrencyCode);

// Domain Events
public record SalesInvoiceSubmittedEvent(SalesInvoice Invoice);
public record SalesInvoicePostedEvent(SalesInvoice Invoice);
public record SalesInvoiceCancelledEvent(SalesInvoice Invoice);
