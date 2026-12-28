using System;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// What one posted Payment Entry paid on one Payment Request. A request can be paid in parts and a
/// payment can cover several requests, so cancelling a payment gives back exactly what it took.
/// ERPNext keeps this on payment_entry_reference.payment_request + allocated_amount.
/// </summary>
public class PaymentRequestSettlement : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid PaymentRequestId { get; private set; }
    public Guid PaymentEntryId { get; private set; }
    public string? PaymentNumber { get; private set; }
    public DateTime PostingDate { get; private set; }

    /// <summary>The document the payment was booked on; an order's request can be paid through its invoice.</summary>
    public string AgainstVoucherType { get; private set; } = null!;
    public Guid AgainstVoucherId { get; private set; }

    /// <summary>Paid amount in the currency of the request.</summary>
    public decimal Amount { get; private set; }

    /// <summary>True once the payment was cancelled. The row stays as history.</summary>
    public bool IsReversed { get; private set; }

    protected PaymentRequestSettlement() { }

    public PaymentRequestSettlement(
        Guid id, PaymentRequest request, PaymentEntry payment,
        string againstVoucherType, Guid againstVoucherId, decimal amount)
        : base(id)
    {
        if (amount <= 0m)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive).WithData("field", nameof(Amount));

        TenantId = request.TenantId;
        PaymentRequestId = request.Id;
        PaymentEntryId = payment.Id;
        PaymentNumber = payment.PaymentNumber;
        PostingDate = payment.PostingDate;
        AgainstVoucherType = againstVoucherType;
        AgainstVoucherId = againstVoucherId;
        Amount = amount;
    }

    public void Reverse() => IsReversed = true;
}
