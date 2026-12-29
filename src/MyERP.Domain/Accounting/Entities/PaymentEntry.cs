using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting.DomainServices;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Payment Entry — records payments received from customers or paid to suppliers.
/// Maps to ERPNext accounts/doctype/payment_entry.
/// </summary>
public class PaymentEntry : FullAuditedAggregateRoot<Guid>, IMultiTenant, IAccountableDocument
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string? PaymentNumber { get; set; }
    public Guid? AmendedFromId { get; set; }
    public int AmendmentIndex { get; set; }
    public PaymentType PaymentType { get; set; }
    public DateTime PostingDate { get; set; }

    /// <summary>Mode: Cash, Bank Transfer, Cheque, Online, etc.</summary>
    public string? ModeOfPayment { get; set; }

    // Party
    public string? PartyType { get; set; } // "Customer" or "Supplier"
    public Guid? PartyId { get; set; }

    // Accounts
    public Guid PaidFromAccountId { get; set; }
    public Guid PaidToAccountId { get; set; }

    /// <summary>
    /// Bank account linked to PaidFromAccountId for Internal Transfer payment entries.
    /// Maps to ERPNext accounts/doctype/payment_entry paid_from_bank_account.
    /// </summary>
    public Guid? PaidFromBankAccountId { get; set; }

    /// <summary>
    /// Bank account linked to PaidToAccountId for Internal Transfer payment entries.
    /// Maps to ERPNext accounts/doctype/payment_entry paid_to_bank_account.
    /// </summary>
    public Guid? PaidToBankAccountId { get; set; }

    /// <summary>Mode of payment (Cash, Bank Transfer, Cheque, etc.).</summary>
    public Guid? ModeOfPaymentId { get; set; }

    /// <summary>Cost center for departmental GL reporting. Propagated to exchange gain/loss JE.</summary>
    public Guid? CostCenterId { get; set; }

    /// <summary>Project for project-wise reporting. Propagated to exchange gain/loss JE.</summary>
    public Guid? ProjectId { get; set; }

    public string CurrencyCode { get; set; } = "MYR";
    public decimal PaidAmount { get; set; }

    /// <summary>Exchange rate of payment currency to company base currency.</summary>
    public decimal ExchangeRate { get; set; } = 1m;

    /// <summary>Exchange rate of the source invoice (for gain/loss calculation).</summary>
    public decimal SourceExchangeRate { get; set; } = 1m;

    /// <summary>
    /// Target exchange rate — used when payment is received in different currency than paid.
    /// Per ERPNext PE set_amounts: received_amount = paid_amount / source_exchange_rate × target_exchange_rate.
    /// Same-currency: TargetExchangeRate = ExchangeRate (no conversion needed).
    /// </summary>
    public decimal TargetExchangeRate { get; set; } = 1m;

    /// <summary>
    /// Received amount in target party currency. Per ERPNext set_amounts:
    /// - Same currency: ReceivedAmount = PaidAmount
    /// - Cross-currency (Receive type): ReceivedAmount = PaidAmount / SourceExchangeRate × TargetExchangeRate
    /// - Cross-currency (Pay type): PaidAmount is the amount going out
    /// </summary>
    public decimal ReceivedAmount { get; set; }

    /// <summary>
    /// Effective source exchange rate for paid-side base conversions.
    /// Falls back to ExchangeRate only when neither source nor target rate is explicitly set.
    /// </summary>
    public decimal EffectiveSourceExchangeRate =>
        SourceExchangeRate > 0m && (SourceExchangeRate != 1m || TargetExchangeRate != 1m)
            ? SourceExchangeRate
            : (ExchangeRate > 0m ? ExchangeRate : 1m);

    /// <summary>
    /// Effective target exchange rate for received-side base conversions.
    /// Falls back to ExchangeRate only when neither source nor target rate is explicitly set.
    /// </summary>
    public decimal EffectiveTargetExchangeRate =>
        TargetExchangeRate > 0m && (TargetExchangeRate != 1m || SourceExchangeRate != 1m)
            ? TargetExchangeRate
            : (ExchangeRate > 0m ? ExchangeRate : 1m);

    /// <summary>Base currency amount (PaidAmount × ExchangeRate).</summary>
    public decimal BaseAmount => PaidAmount * ExchangeRate;

    /// <summary>Base paid amount in company currency using EffectiveSourceExchangeRate, rounded to 2 decimals.</summary>
    public decimal BasePaidAmount => Math.Round(PaidAmount * EffectiveSourceExchangeRate, 2);

    /// <summary>
    /// Base received amount in company currency.
    /// Per ERPNext: base_received_amount = received_amount × target_exchange_rate.
    /// </summary>
    public decimal BaseReceivedAmount => ReceivedAmount * TargetExchangeRate;

    /// <summary>
    /// Exchange gain/loss:
    /// - For Receive/Pay: PaidAmount × (ExchangeRate - SourceExchangeRate)
    /// - For InternalTransfer: (PaidAmount × SourceExchangeRate) - (ReceivedAmount × TargetExchangeRate) - OtherDeductions
    ///   where OtherDeductions is the sum of non-FX deductions (e.g. Bank Charges)
    /// </summary>
    public decimal ExchangeGainLoss
    {
        get
        {
            if (PaymentType == PaymentType.InternalTransfer)
            {
                var otherDeductions = Taxes
                    .Where(t => !t.IsExchangeGainLoss && t.AddDeductTax == TaxAddDeduct.Deduct)
                    .Sum(t => t.TaxAmount);
                var basePaid = PaidAmount * (SourceExchangeRate > 0 ? SourceExchangeRate : ExchangeRate);
                var baseReceived = ReceivedAmount * (TargetExchangeRate > 0 ? TargetExchangeRate : ExchangeRate);
                return Math.Round(basePaid - baseReceived - otherDeductions, 2);
            }
            return PaidAmount * (ExchangeRate - SourceExchangeRate);
        }
    }

    /// <summary>Bank reference / cheque number.</summary>
    public string? ReferenceNumber { get; set; }

    /// <summary>Bank reference / cheque date. Mandatory with the reference number for bank payments (ERPNext reference_date).</summary>
    public DateTime? ReferenceDate { get; set; }

    /// <summary>
    /// Date the bank confirmed this payment cleared (from Bank Clearance / Bank Reconciliation).
    /// Null = outstanding (not yet cleared at the bank). Drives the Bank Reconciliation Statement.
    /// Maps to ERPNext accounts/doctype/bank_clearance clearance_date.
    /// </summary>
    public DateTime? ClearanceDate { get; private set; }

    public string? Notes { get; set; }
    public string? Remarks { get; set; }

    // Linked invoice (optional — can allocate to multiple invoices in future)
    public Guid? AgainstInvoiceId { get; set; }
    public string? AgainstInvoiceType { get; set; } // "SalesInvoice" or "PurchaseInvoice"

    /// <summary>Payment Request this payment was made for. It is settled first when it is posted.</summary>
    public Guid? PaymentRequestId { get; set; }

    // Advance payment against order (when no invoice exists yet)
    /// <summary>Linked Sales Order or Purchase Order for advance payments.</summary>
    public Guid? AgainstOrderId { get; set; }
    /// <summary>"SalesOrder" or "PurchaseOrder".</summary>
    public string? AgainstOrderType { get; set; }

    /// <summary>Whether this is an advance/deposit payment (before invoice).</summary>
    public bool IsAdvance => AgainstOrderId.HasValue && !AgainstInvoiceId.HasValue;

    /// <summary>
    /// Multi-invoice allocation references. Enables split payments where one PE
    /// allocates amounts across multiple invoices/orders.
    /// When populated, these take priority over the legacy AgainstInvoiceId field.
    /// </summary>
    public ICollection<PaymentEntryReference> References { get; private set; } = new List<PaymentEntryReference>();

    /// <summary>
    /// Tax/charge rows on this payment entry. PE has its own tax engine separate from SI/PI.
    /// Per ERPNext: "On Paid Amount" charge type, direction-dependent GL posting.
    /// Per DO-NOT: "Reuse Sales/Purchase Invoice tax engine for PE — PE has its own"
    /// </summary>
    public ICollection<PaymentEntryTax> Taxes { get; private set; } = new List<PaymentEntryTax>();

    /// <summary>
    /// Total tax amount across all non-exchange-gain-loss tax rows.
    /// Excludes exchange G/L entries per gotcha #437.
    /// </summary>
    public decimal TotalTaxes => Taxes.Where(t => !t.IsExchangeGainLoss).Sum(t => t.TaxAmount);

    /// <summary>
    /// Total taxes included in the paid amount (deducted from party's share).
    /// </summary>
    public decimal TotalIncludedTaxes => Taxes.Where(t => t.IncludedInPaidAmount && !t.IsExchangeGainLoss).Sum(t => t.TaxAmount);

    /// <summary>
    /// Signed total of taxes included in the paid amount (Add = +, Deduct = -) per ERPNext get_included_taxes (PR #70338).
    /// </summary>
    public decimal SignedIncludedTaxes => Taxes
        .Where(t => t.IncludedInPaidAmount && !t.IsExchangeGainLoss)
        .Sum(t => t.AddDeductTax == TaxAddDeduct.Deduct ? -t.TaxAmount : t.TaxAmount);

    /// <summary>
    /// Signed total of included taxes in company base currency per ERPNext get_included_taxes (PR #70338).
    /// </summary>
    public decimal BaseSignedIncludedTaxes => Taxes
        .Where(t => t.IncludedInPaidAmount && !t.IsExchangeGainLoss)
        .Sum(t =>
        {
            var baseTax = t.BaseTaxAmount != 0m ? t.BaseTaxAmount : t.TaxAmount * EffectiveSourceExchangeRate;
            return t.AddDeductTax == TaxAddDeduct.Deduct ? -baseTax : baseTax;
        });

    /// <summary>
    /// Total non-exchange deductions (e.g. bank charges, withholding, discounts).
    /// Per ERPNext PR #58437 / commit dbe153a15e.
    /// </summary>
    public decimal TotalDeductions => Taxes
        .Where(t => !t.IsExchangeGainLoss && t.AddDeductTax == TaxAddDeduct.Deduct)
        .Sum(t => t.TaxAmount);

    /// <summary>
    /// Net non-included taxes/charges in payment source currency (backward-compatible view).
    /// </summary>
    public decimal ApplicableTaxes => Taxes
        .Where(t => !t.IncludedInPaidAmount && !t.IsExchangeGainLoss)
        .Sum(t => t.AddDeductTax == TaxAddDeduct.Deduct ? -t.TaxAmount : t.TaxAmount);

    /// <summary>
    /// Net non-included taxes/charges in company base currency.
    /// Per ERPNext set_amounts_after_tax (PR #65786): accumulate base_tax_amount in company currency,
    /// then convert via source_exchange_rate / target_exchange_rate for foreign-currency legs.
    /// </summary>
    public decimal BaseApplicableTaxes => Taxes
        .Where(t => !t.IncludedInPaidAmount && !t.IsExchangeGainLoss)
        .Sum(t =>
        {
            var baseTax = t.BaseTaxAmount != 0m ? t.BaseTaxAmount : t.TaxAmount * EffectiveSourceExchangeRate;
            return t.AddDeductTax == TaxAddDeduct.Deduct ? -baseTax : baseTax;
        });

    /// <summary>
    /// Paid amount after non-included taxes and charges (in PaidFrom currency).
    /// Per ERPNext set_amounts_after_tax (PR #65786): paid_amount + (base_applicable_tax / source_exchange_rate).
    /// </summary>
    public decimal PaidAmountAfterTax => Math.Round(PaidAmount + (BaseApplicableTaxes / EffectiveSourceExchangeRate), 2);

    /// <summary>
    /// Base paid amount after non-included taxes and charges (in company currency).
    /// Per ERPNext set_amounts_after_tax: base_paid_amount + base_applicable_tax.
    /// </summary>
    public decimal BasePaidAmountAfterTax => Math.Round(BasePaidAmount + BaseApplicableTaxes, 2);

    /// <summary>
    /// Received amount after non-included taxes and charges (in PaidTo currency).
    /// Per ERPNext set_amounts_after_tax (PR #65786): received_amount + (base_applicable_tax / target_exchange_rate).
    /// </summary>
    public decimal ReceivedAmountAfterTax => Math.Round(
        (ReceivedAmount != 0m ? ReceivedAmount : PaidAmount) + (BaseApplicableTaxes / EffectiveTargetExchangeRate), 2);

    /// <summary>
    /// Base received amount after non-included taxes and charges (in company currency).
    /// Per ERPNext set_amounts_after_tax: base_received_amount + base_applicable_tax.
    /// </summary>
    public decimal BaseReceivedAmountAfterTax => Math.Round(
        ((ReceivedAmount != 0m ? ReceivedAmount : PaidAmount) * EffectiveTargetExchangeRate) + BaseApplicableTaxes, 2);

    /// <summary>
    /// Returns the effective amount that reaches the bank account in that bank's currency.
    /// For deposits (money received): ReceivedAmountAfterTax.
    /// For withdrawals (money paid): PaidAmountAfterTax.
    /// Per ERPNext PR #57740.
    /// </summary>
    public decimal GetBankSideAmount(bool isDeposit) => isDeposit ? ReceivedAmountAfterTax : PaidAmountAfterTax;

    /// <summary>
    /// Total settled base amount including non-exchange deductions.
    /// Per ERPNext PR #58437 / commit dbe153a15e: includes payment deductions in ledger settlement balance.
    /// </summary>
    public decimal TotalSettledBaseAmount
    {
        get
        {
            var effectiveRate = PaymentType == PaymentType.Receive ? SourceExchangeRate : TargetExchangeRate;
            if (effectiveRate <= 0) effectiveRate = ExchangeRate > 0 ? ExchangeRate : 1m;
            return BaseAmount + (TotalDeductions / effectiveRate);
        }
    }

    /// <summary>
    /// Total outstanding amount across reference rows per ERPNext PR #69626 (<c>total_outstanding_amount</c>).
    /// </summary>
    public decimal TotalOutstandingAmount => Math.Round(References.Sum(r => r.OutstandingAmount), 2);

    /// <summary>
    /// Refuses to settle more on documents than the money that moved, plus what deduction and tax rows
    /// explain. ERPNext reaches the same with "Difference Amount must be zero" on submit.
    /// </summary>
    public void ValidateAllocationCoveredByPayment()
    {
        if (PaymentType == PaymentType.InternalTransfer)
            return;

        var allocated = References.Sum(r => r.AllocatedAmount);
        var available = Math.Max(PaidAmount, ReceivedAmount) + Taxes.Sum(t => Math.Abs(t.TaxAmount));
        if (allocated > available + 0.01m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"The allocated amount {allocated:0.00} is more than the paid amount {available:0.00}. Lower the allocation or raise the payment.");
        }
    }

    /// <summary>
    /// Total amount allocated across reference lines (rounded per ERPNext PR #52997).
    /// </summary>
    public decimal TotalAllocatedAmount => Math.Round(Math.Abs(References.Sum(r => r.AllocatedAmount)), 2);

    /// <summary>
    /// Removes zero-allocated reference rows from <see cref="References"/> per ERPNext PR #69626
    /// (<c>remove_unallocated_references</c>) and returns the number of removed rows.
    /// </summary>
    public int RemoveUnallocatedReferences()
    {
        var toRemove = References.Where(r => r.AllocatedAmount == 0m).ToList();
        foreach (var row in toRemove)
        {
            References.Remove(row);
        }

        return toRemove.Count;
    }

    /// <summary>
    /// Filters out zero-allocated reference rows while preserving existing <c>Idx</c> values on submitted/posted
    /// Payment Entries (re-indexing <c>1..N</c> ONLY on Draft) per ERPNext PR #70678
    /// (<c>PaymentEntry.remove_unallocated_references</c>), because Exchange Gain/Loss journals reference
    /// submitted Payment Entry rows by <c>Idx</c>.
    /// </summary>
    public static IReadOnlyList<(Guid ReferenceId, int Idx, decimal AllocatedAmount)> FilterAllocatedReferencesPreservingSubmittedIndices(
        IEnumerable<(Guid ReferenceId, int Idx, decimal AllocatedAmount)>? rows,
        DocumentStatus status)
    {
        var allocated = (rows ?? Enumerable.Empty<(Guid, int, decimal)>())
            .Where(r => r.AllocatedAmount != 0m)
            .ToList();

        if (status == DocumentStatus.Draft)
        {
            for (int i = 0; i < allocated.Count; i++)
            {
                allocated[i] = (allocated[i].ReferenceId, i + 1, allocated[i].AllocatedAmount);
            }
        }

        return allocated;
    }

    /// <summary>
    /// Computes the next reference row index as <c>max(existingIndices) + 1</c> (or 1 when empty) so
    /// reconciliation appends do not collide with preserved indices per ERPNext PR #70678
    /// (<c>accounts/utils.py: update_reference_in_payment_entry</c>).
    /// </summary>
    public static int GetNextReferenceRowIndex(IEnumerable<int>? existingIndices)
    {
        var max = 0;
        if (existingIndices != null)
        {
            foreach (var idx in existingIndices)
            {
                if (idx > max) max = idx;
            }
        }

        return max + 1;
    }

    /// <summary>
    /// Amount not allocated to any invoice/order. 
    /// UnallocatedAmount = PaidAmount - sum(References.AllocatedAmount) - SignedIncludedTaxes.
    /// Positive value means excess payment (advance/on-account).
    /// Per gotcha #437: exchange gain/loss deductions excluded.
    /// Per PR #52188: rounded to 2 decimal places.
    /// Per PR #70338: deducts included-in-paid-amount taxes from the party share.
    /// </summary>
    public decimal UnallocatedAmount
    {
        get
        {
            var allocated = References.Sum(r => r.AllocatedAmount);
            if (allocated == 0 && AgainstInvoiceId.HasValue)
                allocated = PaidAmount; // Legacy single-invoice: fully allocated
            return Math.Round(Math.Max(0, PaidAmount - allocated - SignedIncludedTaxes), 2);
        }
    }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    // IAccountableDocument
    string IAccountableDocument.DocumentType => "PaymentEntry";
    decimal IAccountableDocument.NetTotal => PaidAmount;
    // What moves through the bank: a charge outside the paid amount is added to it or deducted from it.
    decimal IAccountableDocument.GrandTotal => PaidAmount + ApplicableTaxes;
    decimal IAccountableDocument.TaxAmount => TotalTaxes;
    Guid? IAccountableDocument.CustomerId => PartyType == "Customer" ? PartyId : null;
    Guid? IAccountableDocument.SupplierId => PartyType == "Supplier" ? PartyId : null;

    protected PaymentEntry() { }

    public PaymentEntry(
        Guid id, Guid companyId, PaymentType paymentType, DateTime postingDate,
        decimal paidAmount, Guid paidFromAccountId, Guid paidToAccountId, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        PaymentType = paymentType;
        PostingDate = postingDate;
        PaidAmount = paidAmount;
        PaidFromAccountId = Check.NotDefaultOrNull<Guid>(paidFromAccountId, nameof(paidFromAccountId));
        PaidToAccountId = Check.NotDefaultOrNull<Guid>(paidToAccountId, nameof(paidToAccountId));
        TenantId = tenantId;
        ValidateInternalTransferAccounts();
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (ReceivedAmount == 0)
        {
            SetAmounts();
        }
        else
        {
            // Per ERPNext PR #70338: recompute taxes (including included_in_paid_amount) on submit
            // even when ReceivedAmount is already populated so unallocated/GL amounts update in one pass.
            RecalculateTaxes();
        }

        RemoveUnallocatedReferences();
        ValidateMandatoryAmounts();
        ValidateInternalTransferAccounts();
        ValidatePaymentTypeWithOutstanding();

        Status = DocumentStatus.Submitted;
        AddLocalEvent(new PaymentEntrySubmittedEvent(this));
    }

    /// <summary>
    /// Validates mandatory amounts and exchange rates per ERPNext PR #61273.
    /// Rejects non-positive paid amount, received amount, and exchange rates.
    /// </summary>
    public void ValidateMandatoryAmounts()
    {
        if (PaidAmount <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(PaidAmount));

        if (ReceivedAmount <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(ReceivedAmount));

        if (SourceExchangeRate <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(SourceExchangeRate));

        if (TargetExchangeRate <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(TargetExchangeRate));
    }

    /// <summary>
    /// Validates that Paid From and Paid To accounts are different for an Internal Transfer (ERPNext PR #58529).
    /// </summary>
    public void ValidateInternalTransferAccounts()
    {
        if (PaymentType == PaymentType.InternalTransfer &&
            PaidFromAccountId != Guid.Empty &&
            PaidToAccountId != Guid.Empty &&
            PaidFromAccountId == PaidToAccountId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SameAccountInternalTransfer);
        }
    }

    /// <summary>
    /// Validates that Receive payments against Customer and Pay payments against Payable party types
    /// (Supplier, Employee) do not have a net negative total allocated amount
    /// (gotcha #197, ERPNext PR #70340).
    /// </summary>
    public void ValidatePaymentTypeWithOutstanding()
    {
        if (References.Count == 0)
        {
            return;
        }

        var totalAllocated = References.Sum(r => r.AllocatedAmount);
        if (totalAllocated >= 0m)
        {
            return;
        }

        if (PaymentType == PaymentType.Receive && string.Equals(PartyType, "Customer", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("title", "Incorrect Payment Type")
                .WithData("detail", "Cannot receive payment from Customer with negative total allocated amount.");
        }

        // Per ERPNext PR #70340: for Payable party types (Supplier, Employee), net negative references
        // mean the party owes the company, so money must be received rather than paid.
        if (PaymentType == PaymentType.Pay && IsPayablePartyType(PartyType))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("title", "Incorrect Payment Type")
                .WithData("detail", $"Cannot pay {PartyType} against a net negative outstanding. Receive the balance against the negative documents on their own.");
        }
    }

    /// <summary>
    /// Returns true for party types whose ledger account type is Payable (Supplier, Employee).
    /// </summary>
    public static bool IsPayablePartyType(string? partyType) =>
        string.Equals(partyType, "Supplier", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(partyType, "Employee", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds a tax row to this payment entry. Only allowed in Draft status.
    /// Per DO-NOT: "PE tax account currency MUST equal company currency"
    /// </summary>
    public void AddTax(PaymentEntryTax tax)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Taxes.Add(tax);
    }

    /// <summary>
    /// Calculates all tax amounts based on current PaidAmount and ExchangeRate.
    /// Called before posting to ensure tax amounts are current.
    /// </summary>
    public void RecalculateTaxes()
    {
        var rate = EffectiveSourceExchangeRate;
        foreach (var tax in Taxes)
        {
            tax.Calculate(PaidAmount, rate);
        }
    }

    /// <summary>
    /// Per ERPNext payment_entry.py `set_amounts()`: computes received amount based on exchange rates.
    /// Must be called after PaidAmount, ExchangeRate, SourceExchangeRate, TargetExchangeRate are set.
    /// Algorithm:
    ///   - Same-currency (source=target=company): received = paid (no conversion)
    ///   - Receive type: received = paid (what we got), base_paid = paid × source_rate, base_received = received × target_rate
    ///   - Pay type: paid = what goes out, received = paid / source × target (cross-rate)
    /// Per ERPNext: `received_amount = paid_amount / source_exchange_rate * target_exchange_rate` for cross-currency
    /// </summary>
    public void SetAmounts()
    {
        // Per ERPNext: same currency → received = paid, rates all = ExchangeRate
        if (SourceExchangeRate == TargetExchangeRate || TargetExchangeRate == 0)
        {
            ReceivedAmount = PaidAmount;
            TargetExchangeRate = ExchangeRate;
        }
        else
        {
            // Cross-currency: per ERPNext set_amounts 6-step chain
            // received_amount = paid_amount / source_exchange_rate * target_exchange_rate
            ReceivedAmount = SourceExchangeRate > 0
                ? Math.Round(PaidAmount / SourceExchangeRate * TargetExchangeRate, 2)
                : PaidAmount;
        }

        // Recalculate taxes with current amounts
        RecalculateTaxes();
    }

    public void Post()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (ReceivedAmount == 0)
        {
            SetAmounts();
        }

        ValidateMandatoryAmounts();

        // Per DO-NOT: "Allow duplicate (doctype, name, payment_term, payment_request) in Payment Entry references"
        if (References.Count > 1)
        {
            var duplicateKeys = References
                .GroupBy(r => new { r.ReferenceType, r.ReferenceId })
                .Where(g => g.Count() > 1)
                .ToList();
            if (duplicateKeys.Any())
            {
                var first = duplicateKeys.First().Key;
                throw new BusinessException(MyERPDomainErrorCodes.DuplicatePaymentReference)
                    .WithData("referenceType", first.ReferenceType)
                    .WithData("referenceId", first.ReferenceId);
            }
        }

        Status = DocumentStatus.Posted;
        AddLocalEvent(new PaymentEntryPostedEvent(this));
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Posted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
        AddLocalEvent(new PaymentEntryCancelledEvent(this));
    }

    /// <summary>
    /// Sets or clears the bank clearance date. Pass null to un-clear (reversible).
    /// Per ERPNext bank_clearance.py / PR #61267 (commit 96be98d7d6):
    /// clearance_date must not be earlier than PostingDate, nor earlier than ReferenceDate (cheque_date).
    /// </summary>
    public void SetClearanceDate(DateTime? clearanceDate)
    {
        if (clearanceDate.HasValue && clearanceDate.Value.Date < PostingDate.Date)
            throw new BusinessException(MyERPDomainErrorCodes.ClearanceDateBeforePostingDate)
                .WithData("clearanceDate", clearanceDate.Value)
                .WithData("postingDate", PostingDate);

        if (clearanceDate.HasValue && ReferenceDate.HasValue && clearanceDate.Value.Date < ReferenceDate.Value.Date)
            throw new BusinessException(MyERPDomainErrorCodes.ClearanceDateBeforeChequeDate)
                .WithData("clearanceDate", clearanceDate.Value)
                .WithData("referenceDate", ReferenceDate.Value);

        ClearanceDate = clearanceDate;
    }

    /// <summary>
    /// Resolves the party-account exchange rate for a reference row pointing to a reversed Payment Entry
    /// per ERPNext PR #71837 (<c>payment_entry.get_reference_details</c>):
    /// uses <paramref name="sourceExchangeRate"/> for <see cref="PaymentType.Receive"/> and
    /// <paramref name="targetExchangeRate"/> for <see cref="PaymentType.Pay"/>, falling back to <c>1</c>.
    /// </summary>
    public static decimal ResolveReversePaymentReferenceExchangeRate(
        PaymentType reversePaymentType,
        decimal sourceExchangeRate,
        decimal targetExchangeRate)
    {
        var rate = reversePaymentType == PaymentType.Receive
            ? sourceExchangeRate
            : targetExchangeRate;

        return rate > 0m ? rate : 1m;
    }

    /// <summary>
    /// Computes unallocated amount and its base-currency rounding remainder when reconciling advances
    /// per ERPNext PR #63804 (<c>payment_entry.py: set_unallocated_amount</c> &amp;
    /// <c>get_unallocated_amount_rounding</c>):
    /// - Keeps the signed <c>base_unallocated_amount</c> (without premature clamping to 0) so a
    ///   rounded-up advance fully allocated leaves its true negative base remainder.
    /// - Clamps display <c>unallocated_amount</c> to <c>&gt;= 0</c>.
    /// - Returns <c>0</c> rounding adjustment (instead of writing off an over-allocation) whenever
    ///   <c>rounding &lt; 0</c> and <paramref name="totalAllocatedAmount"/> exceeds the rounded payment balance.
    /// </summary>
    public static (decimal UnallocatedAmount, decimal UnallocatedRoundingAdjustment) CalculateUnallocatedAmountAndRounding(
        PaymentType paymentType,
        decimal baseAmount,
        decimal deductions,
        decimal baseTotalAllocatedAmount,
        decimal includedTaxes,
        decimal totalAllocatedAmount,
        decimal exchangeRate,
        int partyCurrencyPrecision = 2,
        int differencePrecision = 2)
    {
        var rate = exchangeRate > 0m ? exchangeRate : 1m;
        var baseUnallocated = baseAmount - deductions - baseTotalAllocatedAmount - includedTaxes;
        var unallocated = Math.Round(Math.Max(0m, baseUnallocated) / rate, partyCurrencyPrecision, MidpointRounding.AwayFromZero);

        var rounding = baseUnallocated - (unallocated * rate);
        if (rounding < 0m
            && totalAllocatedAmount > Math.Round((baseTotalAllocatedAmount + baseUnallocated) / rate, partyCurrencyPrecision, MidpointRounding.AwayFromZero))
        {
            return (unallocated, 0m);
        }

        var signedRounding = rounding * (paymentType == PaymentType.Pay ? -1m : 1m);
        return (unallocated, Math.Round(signedRounding, differencePrecision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Caps per-payment-term allocated amounts at the remaining invoice outstanding per ERPNext PR #63515
    /// (<c>payment_entry.py: get_reference_as_per_payment_terms</c>): independently rounded multi-currency
    /// payment terms can otherwise sum above the invoice's actual outstanding amount.
    /// Supports both positive invoices and negative credit/debit notes symmetrically.
    /// </summary>
    public static List<(string PaymentTerm, decimal PaymentTermOutstanding, decimal AllocatedAmount)>
        AllocatePaymentScheduleTermsWithinOutstanding(
            decimal invoiceOutstanding,
            IEnumerable<(string PaymentTerm, decimal PaymentTermOutstanding)>? scheduleTerms,
            int precision = 2)
    {
        var results = new List<(string, decimal, decimal)>();
        if (scheduleTerms == null)
        {
            return results;
        }

        var remainingOutstanding = invoiceOutstanding;
        foreach (var (termName, termOutstanding) in scheduleTerms)
        {
            if (termOutstanding == 0m)
            {
                continue;
            }

            var allocated = termOutstanding > 0m
                ? Math.Min(termOutstanding, remainingOutstanding)
                : Math.Max(termOutstanding, remainingOutstanding);

            remainingOutstanding = Math.Round(remainingOutstanding - allocated, precision, MidpointRounding.AwayFromZero);
            results.Add((termName, termOutstanding, allocated));
        }

        return results;
    }

    /// <summary>
    /// Synchronizes an invoice's Payment Schedule rows to match the invoice's absolute outstanding amount
    /// after reconciliation, unreconciliation, or cancellation per ERPNext PR #62671
    /// (<c>accounts/utils.py: sync_payment_schedule_outstanding</c>):
    /// - Earliest due terms are cleared first (<c>delta &gt; 0</c>); latest due terms are restored first (<c>delta &lt; 0</c>).
    /// - Reversals restore <c>PaidAmount</c> first and only roll back <c>DiscountedAmount</c> if additional
    ///   outstanding remains to be restored.
    /// </summary>
    public static void SyncPaymentScheduleToInvoiceOutstanding(
        decimal invoiceOutstanding,
        decimal conversionRate,
        bool partyAccountCurrencyMatchesDocCurrency,
        IList<PaymentScheduleSyncTerm>? terms,
        int precision = 2)
    {
        if (terms == null || terms.Count == 0)
        {
            return;
        }

        var rate = conversionRate > 0m ? conversionRate : 1m;
        var targetOutstanding = partyAccountCurrencyMatchesDocCurrency
            ? invoiceOutstanding
            : (invoiceOutstanding / rate);

        var amount = Math.Round(terms.Sum(t => t.Outstanding) - targetOutstanding, precision, MidpointRounding.AwayFromZero);
        if (amount == 0m)
        {
            return;
        }

        var ordered = amount < 0m
            ? terms.OrderByDescending(t => t.DueDate.Date).ThenByDescending(t => t.Idx).ToList()
            : terms.OrderBy(t => t.DueDate.Date).ThenBy(t => t.Idx).ToList();

        var passes = amount < 0m ? new[] { "paid", "discount" } : new[] { "paid" };
        foreach (var pass in passes)
        {
            foreach (var term in ordered)
            {
                if (amount == 0m)
                {
                    break;
                }

                decimal change;
                if (amount > 0m)
                {
                    change = Math.Min(amount, term.Outstanding);
                }
                else
                {
                    var available = pass == "paid" ? term.PaidAmount : term.DiscountedAmount;
                    change = Math.Max(amount, -available);
                }

                if (change == 0m)
                {
                    continue;
                }

                var baseChange = Math.Round(change * rate, precision, MidpointRounding.AwayFromZero);
                term.Outstanding = Math.Round(term.Outstanding - change, precision, MidpointRounding.AwayFromZero);
                term.BaseOutstanding = Math.Round(term.BaseOutstanding - baseChange, precision, MidpointRounding.AwayFromZero);
                if (pass == "paid")
                {
                    term.PaidAmount = Math.Round(term.PaidAmount + change, precision, MidpointRounding.AwayFromZero);
                    term.BasePaidAmount = Math.Round(term.BasePaidAmount + baseChange, precision, MidpointRounding.AwayFromZero);
                }
                else
                {
                    term.DiscountedAmount = Math.Round(term.DiscountedAmount + change, precision, MidpointRounding.AwayFromZero);
                }

                amount = Math.Round(amount - change, precision, MidpointRounding.AwayFromZero);
            }
        }
    }

    /// <summary>
    /// Caps the paid and discounted amounts reversed on a single payment term during Payment Entry cancel
    /// to what that term currently holds per ERPNext PR #62671 (<c>payment_entry.py</c>).
    /// </summary>
    public static (decimal ReversedAllocatedAmount, decimal ReversedDiscountedAmount) CapCancelledTermReversal(
        decimal allocatedAmount,
        decimal configuredDiscountedAmount,
        decimal currentTermPaidAmount,
        decimal currentTermDiscountedAmount)
    {
        var discounted = Math.Min(configuredDiscountedAmount, currentTermDiscountedAmount);
        var paid = Math.Min(allocatedAmount - discounted, currentTermPaidAmount);
        return (Math.Max(paid, 0m) + discounted, discounted);
    }

    /// <summary>
    /// Computes the payment term early-payment discount actually applied by this Payment Entry's
    /// non-FX, non-dunning discount deductions per ERPNext PR #63056
    /// (<c>payment_entry.py: set_payment_term_discounts</c>), consuming from
    /// <paramref name="remainingDeductionsById"/> so configured discounts that were not actually
    /// deducted are never recorded as applied on the Payment Schedule.
    /// </summary>
    public static decimal CalculateAppliedPaymentTermDiscount(
        PaymentType paymentType,
        DateTime effectivePaymentDate,
        DateTime? termDiscountDate,
        string? termDiscountType,
        decimal termDiscountValue,
        decimal existingTermDiscountedAmount,
        decimal invoiceGrandTotal,
        decimal invoiceConversionRate,
        decimal allocatedAmountInTransactionCurrency,
        IEnumerable<(Guid DeductionId, Guid AccountId, decimal Amount, bool IsExchangeGainLoss, bool IsDunning)>? deductions,
        IReadOnlySet<Guid>? eligibleDiscountAccountIds,
        IDictionary<Guid, decimal> remainingDeductionsById,
        int precision = 2)
    {
        if (!termDiscountDate.HasValue
            || effectivePaymentDate.Date > termDiscountDate.Value.Date
            || existingTermDiscountedAmount > 0m
            || termDiscountValue <= 0m
            || allocatedAmountInTransactionCurrency <= 0m
            || deductions == null
            || eligibleDiscountAccountIds == null)
        {
            return 0m;
        }

        var rate = invoiceConversionRate > 0m ? invoiceConversionRate : 1m;
        var maxTermDiscount = string.Equals(termDiscountType?.Trim(), "Percentage", StringComparison.OrdinalIgnoreCase)
            ? (invoiceGrandTotal * termDiscountValue / 100m)
            : termDiscountValue;
        var capDiscount = Math.Min(maxTermDiscount, allocatedAmountInTransactionCurrency);
        if (capDiscount <= 0m)
        {
            return 0m;
        }

        var sign = paymentType == PaymentType.Pay ? -1m : 1m;
        decimal applied = 0m;

        foreach (var ded in deductions)
        {
            if (ded.IsExchangeGainLoss || ded.IsDunning || !eligibleDiscountAccountIds.Contains(ded.AccountId))
            {
                continue;
            }

            if (!remainingDeductionsById.TryGetValue(ded.DeductionId, out var availableBase))
            {
                availableBase = Math.Max(0m, ded.Amount * sign);
                remainingDeductionsById[ded.DeductionId] = availableBase;
            }

            if (availableBase <= 0m)
            {
                continue;
            }

            var neededBase = Math.Max(0m, capDiscount - applied) * rate;
            var takeBase = Math.Min(availableBase, neededBase);
            applied += takeBase / rate;
            remainingDeductionsById[ded.DeductionId] = availableBase - takeBase;
        }

        return Math.Round(applied, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the booked exchange rate for a multi-currency Journal Entry party allocation on a
    /// Payment Entry per ERPNext PR #62983 (<c>payment_entry.py: get_journal_entry_exchange_rate</c>):
    /// sums <c>(debit - credit) / (debit_in_account_currency - credit_in_account_currency)</c> across
    /// unreferenced or advance-payment-referenced party rows instead of fetching market exchange rate.
    /// Returns <c>1m</c> when net account-currency amount is zero.
    /// </summary>
    public static decimal CalculateJournalEntryPaymentExchangeRate(
        IEnumerable<JournalEntryPartyExchangeRow>? partyAccountRows,
        IReadOnlySet<string>? advancePaymentDocTypes = null)
    {
        if (partyAccountRows == null)
        {
            return 1m;
        }

        decimal totalBase = 0m;
        decimal totalAccountCurrency = 0m;

        foreach (var row in partyAccountRows)
        {
            var isUnreferenced = string.IsNullOrWhiteSpace(row.ReferenceType);
            var isAdvanceReference = !isUnreferenced
                && advancePaymentDocTypes != null
                && advancePaymentDocTypes.Contains(row.ReferenceType!.Trim());
            if (!isUnreferenced && !isAdvanceReference)
            {
                continue;
            }

            totalBase += row.Debit - row.Credit;
            totalAccountCurrency += row.DebitInAccountCurrency - row.CreditInAccountCurrency;
        }

        return totalAccountCurrency != 0m ? totalBase / totalAccountCurrency : 1m;
    }

    /// <summary>
    /// Computes party-account-currency <c>UnallocatedAmount</c> (rounded to party account currency
    /// precision) and the signed base-currency rounding difference carried to <c>DifferenceAmount</c>
    /// and Round-Off GL per ERPNext PR #62984 (<c>payment_entry.py: set_unallocated_amount / get_unallocated_amount_rounding</c>).
    /// </summary>
    public static (decimal UnallocatedAmount, decimal UnallocatedRounding)
        CalculateUnallocatedAmountAndAccountCurrencyRounding(
            PaymentType paymentType,
            bool hasParty,
            decimal basePaidAmount,
            decimal baseReceivedAmount,
            decimal baseTotalAllocatedAmount,
            decimal nonFxDeductions,
            decimal includedTaxes,
            decimal partyAccountExchangeRate,
            int partyAccountCurrencyPrecision = 2,
            int differencePrecision = 2)
    {
        if (!hasParty || paymentType == PaymentType.InternalTransfer)
        {
            return (0m, 0m);
        }

        var raw = paymentType == PaymentType.Receive
            ? basePaidAmount + nonFxDeductions - baseTotalAllocatedAmount
            : baseReceivedAmount - nonFxDeductions - baseTotalAllocatedAmount;
        var baseUnallocated = raw > 0m ? raw - includedTaxes : 0m;

        var rate = partyAccountExchangeRate > 0m ? partyAccountExchangeRate : 1m;
        var unallocated = Math.Round(baseUnallocated / rate, partyAccountCurrencyPrecision, MidpointRounding.AwayFromZero);

        var roundingRaw = baseUnallocated - unallocated * rate;
        var signedRounding = roundingRaw * (paymentType == PaymentType.Pay ? -1m : 1m);
        var rounding = Math.Round(signedRounding, differencePrecision, MidpointRounding.AwayFromZero);

        return (unallocated, rounding);
    }

    /// <summary>
    /// Resolves Payment Reconciliation debit/credit direction and exchange gain/loss polarity from
    /// the selected account's <see cref="AccountSubType"/> (<c>AccountsReceivable</c> vs <c>AccountsPayable</c>)
    /// rather than <c>PartyType == "Customer"</c> per ERPNext PR #62925
    /// (<c>payment_reconciliation.py</c> &amp; <c>exchange_gain_loss.py</c>), enabling Employee
    /// reconciliation on both Receivable and Payable accounts.
    /// </summary>
    public static (bool IsReceivableAccount, bool IsExchangeGain, string GainLossSide)
        ResolveReconciliationPolarityByAccountType(
            AccountSubType? accountSubType,
            decimal differenceAmount)
    {
        var isReceivable = accountSubType == AccountSubType.AccountsReceivable;
        var isGain = isReceivable ? differenceAmount > 0m : differenceAmount < 0m;

        var drOrCr = differenceAmount > 0m ? "Debit" : "Credit";
        if (!isReceivable)
        {
            drOrCr = drOrCr == "Debit" ? "Credit" : "Debit";
        }

        return (isReceivable, isGain, drOrCr);
    }
}

public readonly record struct JournalEntryPartyExchangeRow(
    decimal Debit,
    decimal Credit,
    decimal DebitInAccountCurrency,
    decimal CreditInAccountCurrency,
    string? ReferenceType = null);

public sealed class PaymentScheduleSyncTerm
{
    public int Idx { get; set; }
    public DateTime DueDate { get; set; }
    public decimal Outstanding { get; set; }
    public decimal BaseOutstanding { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal BasePaidAmount { get; set; }
    public decimal DiscountedAmount { get; set; }
}

// Domain Events
public record PaymentEntrySubmittedEvent(PaymentEntry PaymentEntry);
public record PaymentEntryPostedEvent(PaymentEntry PaymentEntry);
public record PaymentEntryCancelledEvent(PaymentEntry PaymentEntry);
