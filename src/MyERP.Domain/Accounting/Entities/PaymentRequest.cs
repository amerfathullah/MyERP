using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Payment Request — request for payment from customer (portal/gateway integration).
/// Can be created from Sales Invoice, Sales Order, or Purchase Order.
/// On payment completion, auto-creates Payment Entry.
/// Maps to ERPNext accounts/doctype/payment_request.
/// </summary>
public class PaymentRequest : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    /// <summary>Payment type: Inward (receive) or Outward (pay).</summary>
    public string PaymentRequestType { get; set; } = "Inward";

    /// <summary>Source document type: SalesInvoice, SalesOrder, PurchaseOrder.</summary>
    public string ReferenceDoctype { get; set; } = null!;
    public Guid ReferenceId { get; set; }
    public string? ReferenceNumber { get; set; }

    /// <summary>Party (Customer or Supplier).</summary>
    public Guid PartyId { get; set; }
    public string PartyType { get; set; } = "Customer";
    public string? PartyName { get; set; }

    public decimal GrandTotal { get; set; }
    public decimal OutstandingAmount { get; set; }
    public string Currency { get; set; } = "MYR";

    /// <summary>Payment gateway (if applicable).</summary>
    public string? PaymentGateway { get; set; }
    public string? PaymentUrl { get; set; }

    /// <summary>Bank account for bank transfers.</summary>
    public Guid? BankAccountId { get; set; }

    /// <summary>Whether this payment request is linked to a recurring subscription.</summary>
    public bool IsASubscription { get; set; }

    /// <summary>Linked subscription ID if created against subscription or subscription invoice.</summary>
    public Guid? SubscriptionId { get; set; }

    public string? EmailTo { get; set; }
    public string? Subject { get; set; }
    public string? Message { get; set; }

    /// <summary>Do not email the customer when the request is submitted. It can still be sent by hand.</summary>
    public bool MuteEmail { get; set; }

    /// <summary>When the payment email last went out; null when it never did.</summary>
    public DateTime? LastEmailSentAt { get; set; }

    public PaymentRequestStatus Status { get; private set; } = PaymentRequestStatus.Draft;

    /// <summary>Submitted and still waiting for money.</summary>
    public bool IsOpen => Status is PaymentRequestStatus.Initiated or PaymentRequestStatus.PartiallyPaid;

    /// <summary>Latest Payment Entry that paid on this request.</summary>
    public Guid? PaymentEntryId { get; set; }

    protected PaymentRequest() { }

    public PaymentRequest(Guid id, Guid companyId, string referenceDoctype,
        Guid referenceId, Guid partyId, string partyType,
        decimal grandTotal, Guid? tenantId = null) : base(id)
    {
        CompanyId = companyId;
        ReferenceDoctype = referenceDoctype;
        ReferenceId = referenceId;
        PartyId = partyId;
        PartyType = partyType;
        PaymentRequestType = string.Equals(partyType, "Supplier", StringComparison.OrdinalIgnoreCase)
            || string.Equals(referenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(referenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase)
            ? "Outward"
            : "Inward";
        GrandTotal = grandTotal;
        OutstandingAmount = grandTotal;
        TenantId = tenantId;
    }

    public static readonly IReadOnlySet<string> AllowedReferenceDoctypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "SalesInvoice",
        "PurchaseInvoice",
        "SalesOrder",
        "PurchaseOrder",
        "PosInvoice",
        "Fees",
        "Subscription",
    };

    public static void ValidateReferenceDoctype(string? referenceDoctype)
    {
        if (string.IsNullOrWhiteSpace(referenceDoctype) || !AllowedReferenceDoctypes.Contains(referenceDoctype.Trim()))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("referenceDoctype", referenceDoctype ?? string.Empty)
                .WithData("detail", $"Payment Requests cannot be created against '{referenceDoctype}'.");
        }
    }

    /// <summary>
    /// Enforces ERPNext <c>validate_payment_route</c>:
    /// Inward requests cannot configure both a Bank Account and a Payment Gateway simultaneously.
    /// Outward requests never use a payment gateway.
    /// </summary>
    public static void ValidatePaymentRoute(string? paymentRequestType, Guid? bankAccountId, string? paymentGateway)
    {
        if (string.Equals(paymentRequestType, "Outward", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (bankAccountId.HasValue && !string.IsNullOrWhiteSpace(paymentGateway))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Select either a Bank Account or a Payment Gateway, not both.");
        }
    }

    public void UpdateDraft(
        decimal grandTotal,
        string? currency,
        Guid? bankAccountId,
        string? paymentGateway,
        string? paymentUrl,
        string? emailTo,
        string? subject,
        string? message)
    {
        if (Status != PaymentRequestStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Payment Requests can be updated.");
        }

        if (grandTotal <= 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "GrandTotal");
        }

        var normalizedGateway = string.Equals(PaymentRequestType, "Outward", StringComparison.OrdinalIgnoreCase)
            ? null
            : string.IsNullOrWhiteSpace(paymentGateway) ? null : paymentGateway.Trim();
        var normalizedUrl = string.Equals(PaymentRequestType, "Outward", StringComparison.OrdinalIgnoreCase)
            ? null
            : string.IsNullOrWhiteSpace(paymentUrl) ? null : paymentUrl.Trim();

        ValidatePaymentRoute(PaymentRequestType, bankAccountId, normalizedGateway);

        GrandTotal = grandTotal;
        OutstandingAmount = grandTotal;
        if (!string.IsNullOrWhiteSpace(currency))
        {
            Currency = currency.Trim();
        }
        BankAccountId = bankAccountId;
        PaymentGateway = normalizedGateway;
        PaymentUrl = normalizedUrl;
        EmailTo = string.IsNullOrWhiteSpace(emailTo) ? null : emailTo.Trim();
        Subject = string.IsNullOrWhiteSpace(subject) ? null : subject.Trim();
        Message = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
    }

    public void Submit()
    {
        if (Status != PaymentRequestStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = PaymentRequestStatus.Initiated;
    }

    public void MarkFailed()
    {
        if (Status != PaymentRequestStatus.Initiated)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only an Initiated Payment Request can be marked Failed.");
        Status = PaymentRequestStatus.Failed;
    }

    public void Retry()
    {
        if (Status != PaymentRequestStatus.Failed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only a Failed Payment Request can be retried.");
        if (OutstandingAmount <= 0m)
        {
            OutstandingAmount = GrandTotal;
        }
        Status = PaymentRequestStatus.Initiated;
    }

    /// <summary>
    /// Takes a payment off the outstanding amount. Per ERPNext <c>update_payment_requests_as_per_pe_references</c>:
    /// Paid once nothing is left, Partially Paid before that, and never more than what is outstanding.
    /// </summary>
    public void ApplyPayment(decimal amount, Guid paymentEntryId)
    {
        if (amount <= 0m)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive).WithData("field", nameof(amount));

        if (!IsOpen || amount > OutstandingAmount)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"The allocated amount {amount:0.00} is greater than the outstanding amount {OutstandingAmount:0.00} of the Payment Request for {ReferenceNumber ?? ReferenceDoctype}.");
        }

        OutstandingAmount -= amount;
        PaymentEntryId = paymentEntryId;
        Status = OutstandingAmount <= 0m ? PaymentRequestStatus.Paid : PaymentRequestStatus.PartiallyPaid;
    }

    /// <summary>Gives back what a cancelled payment had paid. A cancelled request stays cancelled.</summary>
    public void ReversePayment(decimal amount, Guid? remainingPaymentEntryId)
    {
        if (Status is not (PaymentRequestStatus.Paid or PaymentRequestStatus.PartiallyPaid))
            return;

        OutstandingAmount = Math.Min(GrandTotal, OutstandingAmount + amount);
        PaymentEntryId = remainingPaymentEntryId;
        Status = OutstandingAmount >= GrandTotal ? PaymentRequestStatus.Initiated : PaymentRequestStatus.PartiallyPaid;
    }

    /// <summary>
    /// A submitted Inward request asks the customer to pay, so it must say where
    /// (ERPNext <c>validate_payment_destination</c>).
    /// </summary>
    public void ValidatePaymentDestination()
    {
        if (PaymentRequestType == "Inward" && !BankAccountId.HasValue && string.IsNullOrWhiteSpace(PaymentGateway))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Select the company Bank Account the customer pays into, or the Payment Gateway they pay through.");
        }
    }

    public void MarkPaid(Guid paymentEntryId)
    {
        if (!IsOpen)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        PaymentEntryId = paymentEntryId;
        Status = PaymentRequestStatus.Paid;
    }

    /// <summary>
    /// Idempotently marks the Payment Request as Paid per ERPNext PR #72137 (commit 5f6da989bf):
    /// if already Paid, returns <c>false</c> without overwriting <see cref="PaymentEntryId"/>.
    /// </summary>
    public bool RecordPaymentIdempotent(Guid paymentEntryId)
    {
        if (Status == PaymentRequestStatus.Paid)
        {
            return false;
        }

        if (!IsOpen)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        }

        OutstandingAmount = 0m;
        PaymentEntryId = paymentEntryId;
        Status = PaymentRequestStatus.Paid;
        return true;
    }

    /// <summary>
    /// Validates bank account ownership and active status.
    /// Per ERPNext PR #62159 (commit 3419a7c410):
    /// Company accounts must match the request's company; party accounts must match party type and ID.
    /// </summary>
    public void ValidateBankAccount(BankAccount? bankAccount, Guid? bankAccountId)
    {
        if (!bankAccountId.HasValue)
            return;

        if (bankAccount == null || bankAccount.IsDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Bank Account {bankAccountId.Value} is missing or disabled.");
        }

        // Inward is paid into an account of the company, Outward into the party's own account
        var isInward = string.Equals(PaymentRequestType, "Inward", StringComparison.OrdinalIgnoreCase);
        if (isInward != bankAccount.IsCompanyAccount)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", isInward
                    ? $"Bank Account {bankAccount.AccountName} is not a company account. The customer must pay into an account of the company."
                    : $"Bank Account {bankAccount.AccountName} is a company account. Select the account of the {PartyType} to pay into.");
        }

        if (isInward)
        {
            if (bankAccount.CompanyId != CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("detail", $"Bank Account {bankAccount.AccountName} does not belong to Company {CompanyId}.");
            }
        }
        else if (!string.Equals(bankAccount.PartyType, PartyType, StringComparison.OrdinalIgnoreCase) || bankAccount.PartyId != PartyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Bank Account {bankAccount.AccountName} does not belong to {PartyType} {PartyId}.");
        }
    }

    public void Cancel()
    {
        if (Status is PaymentRequestStatus.Paid or PaymentRequestStatus.PartiallyPaid)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot cancel a paid or partially paid payment request. Cancel linked payment entries first.");
        OutstandingAmount = 0m;
        Status = PaymentRequestStatus.Cancelled;
    }

    /// <summary>
    /// Reopens a Paid Payment Request when its settling Payment Entry is cancelled.
    /// Per ERPNext commit 389206f2dc: restores OutstandingAmount and sets status back to Initiated.
    /// </summary>
    public void ReopenOnPaymentCancelled(decimal restoredAmount = 0m)
    {
        if (Status == PaymentRequestStatus.Paid)
        {
            PaymentEntryId = null;
            OutstandingAmount = restoredAmount > 0 ? restoredAmount : GrandTotal;
            Status = PaymentRequestStatus.Initiated;
        }
    }

    /// <summary>
    /// Derives the optional <c>bank_amount</c> passed to Payment Entry creation from a Payment Request
    /// per ERPNext PR #64512 (<c>payment_request.py</c>):
    /// returns <c>null</c> unless the party account is in the reference document's company currency while
    /// the Payment Request is in a different currency, in which case it converts
    /// <paramref name="outstandingAmount"/> using the reference document's <paramref name="refDocumentConversionRate"/>.
    /// </summary>
    public static decimal? ResolvePaymentEntryBankAmount(
        decimal outstandingAmount,
        string partyAccountCurrency,
        string refDocumentCompanyCurrency,
        string requestCurrency,
        decimal refDocumentConversionRate,
        int precision = 2)
    {
        if (string.Equals(partyAccountCurrency, refDocumentCompanyCurrency, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(partyAccountCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase)
            && refDocumentConversionRate > 0m)
        {
            return Math.Round(outstandingAmount / refDocumentConversionRate, precision, MidpointRounding.AwayFromZero);
        }

        return null;
    }

    /// <summary>
    /// Returns <c>true</c> if any submitted/posted Payment Entry reference against the document was
    /// allocated without a Payment Term (paid outside the payment schedule), which blocks creating
    /// schedule-based Payment Requests per ERPNext commit b9338516a3 (<c>is_paid_outside_schedule</c>).
    /// </summary>
    public static bool IsPaidOutsidePaymentSchedule(IEnumerable<Guid?> existingSubmittedPaymentTermIds)
    {
        if (existingSubmittedPaymentTermIds == null)
            return false;

        foreach (var termId in existingSubmittedPaymentTermIds)
        {
            if (!termId.HasValue || termId.Value == Guid.Empty)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Splits <paramref name="allocatedAmount"/> across only the requested unpaid payment terms
    /// per ERPNext commit b9338516a3 (<c>split_by_payment_terms</c> / <c>set_requested_terms</c>).
    /// Returns the per-term allocations and whether the full <paramref name="allocatedAmount"/> was covered.
    /// </summary>
    public static (IReadOnlyList<(Guid PaymentTermId, decimal AllocatedAmount)> Allocations, bool IsFullyAllocated)
        SplitAllocationByRequestedTerms(
            decimal allocatedAmount,
            IEnumerable<(Guid PaymentTermId, decimal UnpaidAmount)> unpaidTerms,
            IReadOnlySet<Guid> requestedTermIds,
            int precision = 2)
    {
        var remaining = Math.Round(allocatedAmount, precision, MidpointRounding.AwayFromZero);
        if (remaining <= 0m || unpaidTerms == null || requestedTermIds == null || requestedTermIds.Count == 0)
        {
            return (Array.Empty<(Guid, decimal)>(), false);
        }

        var allocations = new List<(Guid PaymentTermId, decimal AllocatedAmount)>();
        foreach (var term in unpaidTerms)
        {
            if (remaining <= 0m)
                break;

            if (!requestedTermIds.Contains(term.PaymentTermId))
                continue;

            var unpaid = Math.Round(term.UnpaidAmount, precision, MidpointRounding.AwayFromZero);
            if (unpaid <= 0m)
                continue;

            var take = Math.Min(remaining, unpaid);
            allocations.Add((term.PaymentTermId, take));
            remaining = Math.Round(remaining - take, precision, MidpointRounding.AwayFromZero);
        }

        var totalAllocated = Math.Round(allocations.Sum(a => a.AllocatedAmount), precision, MidpointRounding.AwayFromZero);
        var target = Math.Round(allocatedAmount, precision, MidpointRounding.AwayFromZero);
        return (allocations, totalAllocated == target);
    }

    /// <summary>
    /// Resolves selected payment schedule rows strictly from the reference document's own schedule
    /// per ERPNext PR #62730 (<c>payment_request.py: get_selected_payment_schedules</c>), preventing
    /// callers from injecting tampered schedule amounts or rows belonging to another document.
    /// </summary>
    public static IReadOnlyList<(Guid ScheduleRowId, decimal PaymentAmount, string Currency)>
        ResolveSelectedPaymentSchedulesFromReference(
            string referenceDoctype,
            string referenceName,
            string referenceCurrency,
            IEnumerable<(Guid ScheduleRowId, decimal PaymentAmount)>? referenceSchedules,
            IEnumerable<Guid>? selectedScheduleRowIds)
    {
        if (selectedScheduleRowIds == null)
        {
            return Array.Empty<(Guid, decimal, string)>();
        }

        var scheduleMap = (referenceSchedules ?? Enumerable.Empty<(Guid ScheduleRowId, decimal PaymentAmount)>())
            .ToDictionary(s => s.ScheduleRowId, s => s.PaymentAmount);

        var resolved = new Dictionary<Guid, (Guid ScheduleRowId, decimal PaymentAmount, string Currency)>();
        foreach (var rowId in selectedScheduleRowIds)
        {
            if (!scheduleMap.TryGetValue(rowId, out var authoritativeAmount))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("scheduleRowId", rowId)
                    .WithData("referenceDoctype", referenceDoctype)
                    .WithData("referenceName", referenceName)
                    .WithData("detail", $"Payment Schedule {rowId} does not belong to {referenceDoctype} {referenceName}.");
            }

            resolved[rowId] = (rowId, authoritativeAmount, referenceCurrency);
        }

        return resolved.Values.ToList();
    }

    /// <summary>
    /// Enforces the caller's own Submit permission when <c>make_payment_request</c> is asked to
    /// immediately submit a newly inserted Payment Request per ERPNext PR #62729
    /// (<c>payment_request.py: make_payment_request</c>): insert may run with elevated permissions,
    /// but submit must still verify the caller's Submit permission.
    /// </summary>
    public static void ValidateSubmitPermissionOnCreate(bool submitDoc, bool callerHasSubmitPermission)
    {
        if (submitDoc && !callerHasSubmitPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not permitted to submit Payment Request.");
        }
    }

    /// <summary>
    /// Resolves the default company Bank Account for a Payment Request without a gateway per ERPNext PR #72464
    /// (<c>bank_account.py: get_default_company_bank_account</c>):
    /// only reads a party-level default bank account when the party type actually supports the field
    /// (e.g. Customer/Supplier, NOT Student/Fees), and verifies the bank account belongs to
    /// <paramref name="companyId"/> and is enabled before falling back to <paramref name="companyDefaultBankAccountId"/>.
    /// </summary>
    public static Guid? ResolveDefaultCompanyBankAccountForParty(
        bool partyTypeHasDefaultBankAccountField,
        Guid? partyDefaultBankAccountId,
        Guid? partyBankAccountCompanyId,
        bool partyBankAccountDisabled,
        Guid companyId,
        Guid? companyDefaultBankAccountId)
    {
        if (partyTypeHasDefaultBankAccountField
            && partyDefaultBankAccountId.HasValue
            && partyDefaultBankAccountId.Value != Guid.Empty
            && partyBankAccountCompanyId == companyId
            && !partyBankAccountDisabled)
        {
            return partyDefaultBankAccountId.Value;
        }

        return companyDefaultBankAccountId;
    }

    /// <summary>
    /// Computes the remaining amount an Order Payment Request may still request per ERPNext PR #72137
    /// (commit <c>77ffa99d51</c>): deducts not only direct order advances (<paramref name="orderAdvancePaid"/>)
    /// and existing active requests, but also amounts already paid on invoices billed against the order
    /// (<paramref name="billedInvoicesPaidAmount"/>) so already-settled order amounts are never requested again.
    /// </summary>
    public static decimal CalculateRequestableOrderAmount(
        decimal orderGrandTotal,
        decimal orderAdvancePaid,
        decimal billedInvoicesPaidAmount,
        decimal existingRequestedAmount,
        int precision = 2)
    {
        var remaining = orderGrandTotal - orderAdvancePaid - billedInvoicesPaidAmount - existingRequestedAmount;
        return Math.Max(0m, Math.Round(remaining, precision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Caps a Payment Order payout at the amount still owed on the referenced voucher per ERPNext PR #72137
    /// (commit <c>a20c37e4c4</c>): never pays more than <c>max(referenceOwedAmount, 0)</c>.
    /// </summary>
    public static decimal CalculatePaymentOrderPayableAmount(
        decimal referenceOwedAmount,
        decimal requestedAmount,
        int precision = 2)
    {
        var capped = Math.Min(Math.Max(requestedAmount, 0m), Math.Max(referenceOwedAmount, 0m));
        return Math.Round(capped, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Validates that the Payment Request's party type and party match the referenced document
    /// per ERPNext PR #62474 (<c>payment_request.py: validate_party</c>).
    /// </summary>
    public static void ValidatePartyMatchesReference(
        string? partyType,
        Guid? partyId,
        string referenceDoctype,
        string? expectedReferencePartyType,
        Guid? referencePartyId)
    {
        if (string.IsNullOrWhiteSpace(partyType))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(expectedReferencePartyType)
            || !string.Equals(partyType.Trim(), expectedReferencePartyType.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("partyType", partyType)
                .WithData("referenceDoctype", referenceDoctype ?? string.Empty)
                .WithData("detail", $"Party Type {partyType} is not valid for {referenceDoctype}.");
        }

        if (partyId.HasValue && partyId.Value != Guid.Empty && partyId != referencePartyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("partyType", partyType)
                .WithData("partyId", partyId.Value)
                .WithData("referenceDoctype", referenceDoctype ?? string.Empty)
                .WithData("detail", $"{partyType} {partyId.Value} is not the {partyType} of {referenceDoctype}.");
        }
    }

    /// <summary>
    /// Rejects zero-amount Payment Requests unconditionally (even when <c>payment_reference</c> is set)
    /// per ERPNext PR #62474 (<c>payment_request.py: validate_payment_request_amount</c>).
    /// </summary>
    public static void ValidateGrandTotalNonZero(decimal grandTotal)
    {
        if (grandTotal == 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Grand Total cannot be zero.");
        }
    }

    /// <summary>
    /// Determines whether a payment gateway authorization callback should mark the Payment Request as Paid
    /// per ERPNext PR #62474 (<c>payment_request.py: on_payment_authorized</c>):
    /// returns <c>true</c> only when <paramref name="gatewayStatus"/> is <c>Authorized</c> or
    /// <c>Completed</c> and the request is not already <see cref="PaymentRequestStatus.Paid"/>.
    /// </summary>
    public static bool ShouldMarkPaidOnGatewayCallback(string? gatewayStatus, PaymentRequestStatus currentStatus)
    {
        if (currentStatus == PaymentRequestStatus.Paid || string.IsNullOrWhiteSpace(gatewayStatus))
        {
            return false;
        }

        var normalized = gatewayStatus.Trim();
        return normalized.Equals("Authorized", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("Completed", StringComparison.OrdinalIgnoreCase);
    }
}

public enum PaymentRequestStatus
{
    Draft = 0,
    Initiated = 1,
    Paid = 2,
    Cancelled = 3,
    Failed = 4,
    PartiallyPaid = 5
}
