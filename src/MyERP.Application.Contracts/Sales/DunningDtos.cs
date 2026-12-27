using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;

namespace MyERP.Sales;

public class DunningDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public Guid CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public DateTime PostingDate { get; set; }
    public int DunningLevel { get; set; }
    public Guid? DunningTypeId { get; set; }
    public decimal TotalOutstanding { get; set; }
    public decimal DunningFee { get; set; }
    public decimal InterestAmount { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal DunningAmount { get; set; }
    public decimal PaidDunningAmount { get; set; }
    public decimal UnpaidDunningAmount { get; set; }
    public string Currency { get; set; } = "MYR";
    public decimal ConversionRate { get; set; } = 1m;
    public decimal BaseDunningAmount { get; set; }
    public decimal UnpaidBaseDunningAmount { get; set; }
    public Guid? IncomeAccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    public decimal RateOfInterest { get; set; }
    public int Status { get; set; }
    public int OverduePaymentCount { get; set; }
    public DateTime? EmailSentAt { get; set; }
    public string? EmailSentTo { get; set; }
    public string? DunningTypeName { get; set; }
    public string? Language { get; set; }
    public string? BodyText { get; set; }
    public string? ClosingText { get; set; }

    /// <summary>Later paid notice that settled this one.</summary>
    public Guid? SupersededById { get; set; }

    /// <summary>Detailed overdue invoice entries (per ERPNext dunning_overdue_payment child table).</summary>
    public List<DunningOverduePaymentDto> OverduePayments { get; set; } = new();
}

/// <summary>Per-invoice detail in a Dunning (shows which invoices are overdue and by how much).</summary>
public class DunningOverduePaymentDto
{
    public Guid SalesInvoiceId { get; set; }
    public Guid? PaymentScheduleId { get; set; }
    public string? InvoiceNumber { get; set; }
    public decimal OutstandingAmount { get; set; }
    public DateTime DueDate { get; set; }
    public int OverdueDays { get; set; }

    /// <summary>Date interest starts: the due date, or the last paid notice for this payment.</summary>
    public DateTime? InterestFrom { get; set; }
    public decimal InterestAmount { get; set; }
    public int DunningLevel { get; set; }
}

public class GetOverduePaymentsInput
{
    public Guid CompanyId { get; set; }
    public Guid CustomerId { get; set; }
    public DateTime PostingDate { get; set; }

    /// <summary>Draft being edited, left out when counting earlier notices.</summary>
    public Guid? DunningId { get; set; }
}

/// <summary>Overdue invoice or installment that can be put on a notice, in the invoice currency.</summary>
public class OverduePaymentLookupDto
{
    public Guid SalesInvoiceId { get; set; }
    public Guid? PaymentScheduleId { get; set; }
    public string InvoiceNumber { get; set; } = null!;
    public string? PaymentTerm { get; set; }
    public string Currency { get; set; } = null!;
    public decimal ExchangeRate { get; set; }
    public DateTime DueDate { get; set; }
    public decimal OutstandingAmount { get; set; }
    public int OverdueDays { get; set; }
    public DateTime InterestFrom { get; set; }
    public int DunningLevel { get; set; }
}

public class CreateDunningDto
{
    public Guid CompanyId { get; set; }
    public Guid CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public DateTime PostingDate { get; set; }
    public Guid? DunningTypeId { get; set; }
    /// <summary>Fee in the notice currency. Null takes the fee of the Dunning Type.</summary>
    public decimal? DunningFee { get; set; }
    /// <summary>Interest to charge as is. Left at 0, interest is worked out from the rate.</summary>
    public decimal InterestAmount { get; set; }
    /// <summary>Yearly interest rate (%). Null takes the rate of the Dunning Type.</summary>
    public decimal? InterestRatePerAnnum { get; set; }
    public string? Currency { get; set; }
    public decimal? ConversionRate { get; set; }
    public Guid? IncomeAccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    /// <summary>Letter language. Null takes the default letter of the Dunning Type.</summary>
    [StringLength(DunningTypeConsts.MaxLanguageLength)]
    public string? Language { get; set; }
    /// <summary>Letter text. Null takes the text of the Dunning Type.</summary>
    [StringLength(DunningTypeConsts.MaxRenderedTextLength)]
    public string? BodyText { get; set; }
    [StringLength(DunningTypeConsts.MaxRenderedTextLength)]
    public string? ClosingText { get; set; }
    public CreateDunningOverdueDto[] OverduePayments { get; set; } = [];
}

public class UpdateDunningDto : CreateDunningDto
{
}

public class CreateDunningOverdueDto
{
    public Guid SalesInvoiceId { get; set; }
    public Guid? PaymentScheduleId { get; set; }
    public decimal OutstandingAmount { get; set; }
    public DateTime DueDate { get; set; }
    public int OverdueDays { get; set; }
}

public class CreateDunningFromInvoiceDto
{
    public Guid SalesInvoiceId { get; set; }
    public List<Guid>? PaymentScheduleIds { get; set; }
}

public class SendDunningEmailDto
{
    public string? RecipientEmail { get; set; }
    public string? Cc { get; set; }
}

/// <summary>Input for batch auto-generating dunnings for all overdue customers in a company.</summary>
public class AutoGenerateDunningsDto
{
    public Guid CompanyId { get; set; }
    /// <summary>Date to evaluate overdue status against. Defaults to today if null.</summary>
    public DateTime? AsOfDate { get; set; }
    /// <summary>Yearly interest rate (%). Null takes the rate of the default Dunning Type.</summary>
    public decimal? InterestRatePerAnnum { get; set; }
    /// <summary>Fee per notice in company currency. Null takes the fee of the default Dunning Type.</summary>
    public decimal? DunningFeePerCustomer { get; set; }
}

/// <summary>Result of auto-generate dunnings batch operation.</summary>
public class AutoGenerateDunningsResultDto
{
    public int CustomersScanned { get; set; }
    public int CreatedCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public decimal TotalOverdueAmount { get; set; }
}
