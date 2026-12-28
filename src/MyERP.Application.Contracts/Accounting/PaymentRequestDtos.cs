using System;
using Volo.Abp.Application.Dtos;

namespace MyERP.Accounting;

public class PaymentRequestDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public string PaymentRequestType { get; set; } = null!;
    public string ReferenceDoctype { get; set; } = null!;
    public Guid ReferenceId { get; set; }
    public string? ReferenceNumber { get; set; }
    public Guid PartyId { get; set; }
    public string PartyType { get; set; } = null!;
    public string? PartyName { get; set; }
    public string? EmailTo { get; set; }
    public string? Subject { get; set; }
    public string? Message { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal OutstandingAmount { get; set; }
    public string Currency { get; set; } = null!;
    public Guid? BankAccountId { get; set; }
    public string? PaymentGateway { get; set; }
    public string? PaymentUrl { get; set; }
    public int Status { get; set; }
    public bool IsASubscription { get; set; }
    public Guid? SubscriptionId { get; set; }
    public Guid? PaymentEntryId { get; set; }
    public bool MuteEmail { get; set; }
    public DateTime? LastEmailSentAt { get; set; }
    public DateTime CreationTime { get; set; }

    /// <summary>Set by submit when the payment email did not go out. The request is submitted all the same.</summary>
    public string? EmailWarning { get; set; }
}

public class CreatePaymentRequestDto
{
    public Guid CompanyId { get; set; }
    public string PaymentRequestType { get; set; } = "Inward";
    public string ReferenceDoctype { get; set; } = null!;
    public Guid ReferenceId { get; set; }
    public Guid PartyId { get; set; }
    public string PartyType { get; set; } = "Customer";
    public string? PartyName { get; set; }
    public decimal GrandTotal { get; set; }
    public string Currency { get; set; } = "MYR";
    public bool IsASubscription { get; set; }
    public Guid? SubscriptionId { get; set; }
    public string? EmailTo { get; set; }
    public string? Subject { get; set; }
    public Guid? BankAccountId { get; set; }
    public string? PaymentGateway { get; set; }
    public string? PaymentUrl { get; set; }
    public string? Message { get; set; }
    public bool MuteEmail { get; set; }
}

/// <summary>One payment on a Payment Request.</summary>
public class PaymentRequestPaymentDto : EntityDto<Guid>
{
    public Guid PaymentEntryId { get; set; }
    public string? PaymentNumber { get; set; }
    public DateTime PostingDate { get; set; }
    public decimal Amount { get; set; }
    public bool IsReversed { get; set; }
}

public class UpdatePaymentRequestDto
{
    public bool MuteEmail { get; set; }
    public decimal GrandTotal { get; set; }
    public string Currency { get; set; } = "MYR";
    public Guid? BankAccountId { get; set; }
    public string? PaymentGateway { get; set; }
    public string? PaymentUrl { get; set; }
    public string? EmailTo { get; set; }
    public string? Subject { get; set; }
    public string? Message { get; set; }
}

public class PaymentRequestReferenceDefaultsDto
{
    public Guid CompanyId { get; set; }
    public string PaymentRequestType { get; set; } = "Inward";
    public string ReferenceDoctype { get; set; } = null!;
    public Guid ReferenceId { get; set; }
    public string? ReferenceNumber { get; set; }
    public string PartyType { get; set; } = "Customer";
    public Guid PartyId { get; set; }
    public string? PartyName { get; set; }
    public string? EmailTo { get; set; }
    public string Currency { get; set; } = "MYR";
    public decimal ReferenceGrandTotal { get; set; }
    public decimal ExistingRequestedAmount { get; set; }
    public decimal RemainingRequestableAmount { get; set; }
    public Guid? DefaultBankAccountId { get; set; }
    public bool IsASubscription { get; set; }
    public Guid? SubscriptionId { get; set; }
    public string? SuggestedSubject { get; set; }
    public string? SuggestedMessage { get; set; }
}

public class ResendPaymentEmailResultDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = null!;
    public string? SentTo { get; set; }
}

public class PaymentRequestSummaryDto
{
    public Guid Id { get; set; }
    public string PaymentRequestType { get; set; } = null!;
    public string ReferenceDoctype { get; set; } = null!;
    public Guid ReferenceId { get; set; }
    public string PartyType { get; set; } = null!;
    public Guid PartyId { get; set; }
    public string? PartyName { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal OutstandingAmount { get; set; }
    public string Currency { get; set; } = null!;
    public int Status { get; set; }
    public string StatusName { get; set; } = null!;
    public string? PaymentUrl { get; set; }
    public string? PaymentGateway { get; set; }
    public Guid? PaymentEntryId { get; set; }
    public bool CanEdit { get; set; }
    public bool CanDelete { get; set; }
    public bool CanSubmit { get; set; }
    public bool CanPay { get; set; }
    public bool CanResendEmail { get; set; }
    public bool CanMarkFailed { get; set; }
    public bool CanRetry { get; set; }
    public bool CanCancel { get; set; }
}

public class PaymentRequestSubscriptionPlanDto
{
    public Guid PlanId { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
}
