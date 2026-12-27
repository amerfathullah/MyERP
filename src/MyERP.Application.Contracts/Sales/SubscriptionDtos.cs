using System;
using System.Collections.Generic;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;

namespace MyERP.Sales;

public class SubscriptionDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public Guid PartyId { get; set; }
    public string PartyType { get; set; } = null!;
    public string? PartyName { get; set; }
    public string? SubscriptionNumber { get; set; }
    public string BillingInterval { get; set; } = null!;
    public int BillingIntervalCount { get; set; }
    public bool FollowCalendarMonths { get; set; }
    public bool IsPrepaid { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public DateTime? CurrentInvoiceStart { get; set; }
    public DateTime? CurrentInvoiceEnd { get; set; }
    public int DaysUntilDue { get; set; }
    public int CancelAfterGraceDays { get; set; }
    public int TrialPeriodDays { get; set; }
    public DateTime? TrialEndDate { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    public DateTime? CancellationDate { get; set; }
    public Guid? CostCenterId { get; set; }
    public decimal TotalPerInterval { get; set; }
    public int Status { get; set; }
    public SubscriptionPlanDto[] Plans { get; set; } = [];

    /// <summary>Set by CancelAsync when cancelling an Active, postpaid subscription mid-period
    /// generated a prorated final invoice for the partial period consumed. Null otherwise (prepaid,
    /// already past period end, no plans, or the cancellation wasn't from Active).</summary>
    public GeneratedInvoiceDto? FinalProratedInvoice { get; set; }
}

public class SubscriptionPlanDto
{
    public Guid Id { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public Guid? CostCenterId { get; set; }
}

public class CreateSubscriptionDto
{
    public Guid CompanyId { get; set; }
    public Guid PartyId { get; set; }
    public string PartyType { get; set; } = "Customer";
    public string? PartyName { get; set; }
    public string BillingInterval { get; set; } = "Monthly";
    public int BillingIntervalCount { get; set; } = 1;
    public bool FollowCalendarMonths { get; set; }
    public bool IsPrepaid { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public int DaysUntilDue { get; set; }
    public int CancelAfterGraceDays { get; set; }
    public int TrialPeriodDays { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    public CreateSubscriptionPlanDto[] Plans { get; set; } = [];
}

public class UpdateSubscriptionDto
{
    public DateTime? EndDate { get; set; }
    public bool FollowCalendarMonths { get; set; }
    public bool IsPrepaid { get; set; }
    public int DaysUntilDue { get; set; }
    public int CancelAfterGraceDays { get; set; }
    public int TrialPeriodDays { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    public CreateSubscriptionPlanDto[]? Plans { get; set; }
}

public class CreateSubscriptionPlanDto
{
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
}

public class GeneratedInvoiceDto
{
    public Guid InvoiceId { get; set; }
    public string? InvoiceNumber { get; set; }
    public string InvoiceType { get; set; } = "SalesInvoice";
    public decimal GrandTotal { get; set; }
    public DateTime? PeriodStart { get; set; }
    public DateTime? PeriodEnd { get; set; }
}

public class SubscriptionInvoiceListItemDto
{
    public Guid Id { get; set; }
    public string InvoiceNumber { get; set; } = null!;
    public string InvoiceType { get; set; } = "SalesInvoice";
    public DateTime IssueDate { get; set; }
    public DateTime? DueDate { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal OutstandingAmount { get; set; }
    public int Status { get; set; }
    public bool IsReturn { get; set; }
}

public class PlanDimensionsDto
{
    public Guid? CostCenterId { get; set; }
}
