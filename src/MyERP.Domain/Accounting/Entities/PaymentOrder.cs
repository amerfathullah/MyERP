using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Payment Order — batches pending Payment Requests or Payment Entries for a single bank
/// submission run (cheque printing / bank file). Maps to ERPNext accounts/doctype/payment_order.
/// </summary>
public class PaymentOrder : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string? OrderNumber { get; set; }
    public PaymentOrderType PaymentOrderType { get; set; }
    public DateTime PostingDate { get; set; }

    /// <summary>Supplier — required and meaningful only for PaymentOrderType.PaymentRequest.</summary>
    public Guid? PartyId { get; set; }

    public Guid CompanyBankAccountId { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    /// <summary>If this order amends a cancelled one.</summary>
    public Guid? AmendedFromId { get; set; }

    private readonly List<PaymentOrderReference> _references = new();
    public IReadOnlyList<PaymentOrderReference> References => _references.AsReadOnly();

    protected PaymentOrder() { }

    public PaymentOrder(Guid id, Guid companyId, PaymentOrderType paymentOrderType, DateTime postingDate,
        Guid companyBankAccountId, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        PaymentOrderType = paymentOrderType;
        PostingDate = postingDate;
        CompanyBankAccountId = Check.NotDefaultOrNull<Guid>(companyBankAccountId, nameof(companyBankAccountId));
        TenantId = tenantId;
    }

    public PaymentOrderReference AddReference(string referenceType, Guid referenceId, decimal amount,
        Guid? supplierId, string? modeOfPayment, Guid bankAccountId, string? paymentReference = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Per ERPNext commit b831144207: prevent mixed payment sources in payment orders
        var expectedType = PaymentOrderType == PaymentOrderType.PaymentRequest ? "PaymentRequest" : "PaymentEntry";
        if (!string.Equals(referenceType, expectedType, StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Only {expectedType} references are allowed in this Payment Order.");
        }

        if (amount <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "Amount");
        }

        var reference = new PaymentOrderReference(Guid.NewGuid(), Id, referenceType, referenceId, amount)
        {
            SupplierId = supplierId,
            ModeOfPayment = modeOfPayment,
            BankAccountId = bankAccountId,
            PaymentReference = paymentReference,
        };
        _references.Add(reference);
        return reference;
    }

    /// <summary>
    /// Validates company bank account is active and belongs to the Payment Order's company.
    /// Per ERPNext PR #62159 (commit 2de828812f).
    /// </summary>
    public void ValidateCompanyBankAccount(BankAccount? bankAccount)
    {
        if (bankAccount == null || bankAccount.IsDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Bank Account {CompanyBankAccountId} is missing or disabled.");
        }

        if (!bankAccount.IsCompanyAccount || bankAccount.CompanyId != CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Bank Account {bankAccount.AccountName} must be a company account belonging to Company {CompanyId}.");
        }
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (_references.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.PaymentOrderHasNoReferences);

        Status = DocumentStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>Reference rows for one supplier, batched by <see cref="PaymentOrderAppService.MakePaymentRecordsAsync"/> into a single Journal Entry.</summary>
    public IEnumerable<PaymentOrderReference> ReferencesForSupplier(Guid supplierId) =>
        _references.Where(r => r.SupplierId == supplierId);

    /// <summary>
    /// Computes the ERPNext-compatible fulfillment status (<c>Draft</c>, <c>Pending</c>,
    /// <c>Partially Paid</c>, <c>Completed</c>, <c>Cancelled</c>) for a Payment Order
    /// per ERPNext commit fcc9eec20f (<c>payment_order.py: get_payment_order_status</c>).
    /// </summary>
    public static string ResolveFulfillmentStatus(
        DocumentStatus docStatus,
        PaymentOrderType orderType,
        IReadOnlyCollection<PaymentOrderReferenceStatusInput>? references)
    {
        if (docStatus == DocumentStatus.Draft)
            return "Draft";

        if (docStatus == DocumentStatus.Cancelled)
            return "Cancelled";

        // Orders created from already-submitted Payment Entries are immediately Completed.
        if (orderType == PaymentOrderType.PaymentEntry)
            return "Completed";

        if (references == null || references.Count == 0)
            return "Pending";

        static bool IsPaidRow(PaymentOrderReferenceStatusInput row)
        {
            if (row.RequestStatus is PaymentRequestStatus.Paid or PaymentRequestStatus.Cancelled)
                return true;

            if (row.HasSubmittedPaymentRecord)
                return true;

            return row.RequestGrandTotal > 0m && row.RequestOutstandingAmount <= 0m;
        }

        var paidCount = 0;
        var hasPartial = false;
        foreach (var row in references)
        {
            if (IsPaidRow(row))
            {
                paidCount++;
            }
            else if (row.RequestGrandTotal > 0m
                && row.RequestOutstandingAmount > 0m
                && row.RequestOutstandingAmount < row.RequestGrandTotal)
            {
                hasPartial = true;
            }
        }

        if (paidCount == references.Count)
            return "Completed";

        if (paidCount > 0 || hasPartial)
            return "Partially Paid";

        return "Pending";
    }
}

public readonly record struct PaymentOrderReferenceStatusInput(
    PaymentRequestStatus? RequestStatus,
    decimal RequestGrandTotal,
    decimal RequestOutstandingAmount,
    bool HasSubmittedPaymentRecord);

/// <summary>Payment Order Reference — one payable/receivable document batched into the order.</summary>
public class PaymentOrderReference : Entity<Guid>
{
    public Guid PaymentOrderId { get; set; }

    /// <summary>Document type: "PaymentRequest" or "PaymentEntry".</summary>
    public string ReferenceType { get; set; } = null!;
    public Guid ReferenceId { get; set; }

    public decimal Amount { get; set; }
    public Guid? SupplierId { get; set; }
    public string? ModeOfPayment { get; set; }
    public Guid BankAccountId { get; set; }
    public string? PaymentReference { get; set; }

    protected PaymentOrderReference() { }

    public PaymentOrderReference(Guid id, Guid paymentOrderId, string referenceType, Guid referenceId, decimal amount)
        : base(id)
    {
        PaymentOrderId = paymentOrderId;
        ReferenceType = referenceType;
        ReferenceId = referenceId;
        Amount = amount;
    }
}
