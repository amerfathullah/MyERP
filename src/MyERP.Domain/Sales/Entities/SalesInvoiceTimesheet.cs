using System;
using Volo.Abp.Domain.Entities;

namespace MyERP.Sales.Entities;

/// <summary>
/// One employee time log charged on a Sales Invoice. Maps to ERPNext accounts/doctype/sales_invoice_timesheet.
/// The time log itself is only marked as billed when the invoice is submitted, so a draft
/// invoice never blocks or loses billable hours.
/// </summary>
public class SalesInvoiceTimesheet : Entity<Guid>
{
    public Guid SalesInvoiceId { get; set; }
    public Guid TimesheetId { get; set; }
    public Guid TimesheetDetailId { get; set; }
    public string ActivityType { get; set; } = null!;
    public string? Description { get; set; }
    public decimal BillingHours { get; set; }

    /// <summary>Billing amount in invoice currency.</summary>
    public decimal BillingAmount { get; set; }

    protected SalesInvoiceTimesheet() { }

    public SalesInvoiceTimesheet(
        Guid id, Guid salesInvoiceId, Guid timesheetId, Guid timesheetDetailId,
        string activityType, string? description, decimal billingHours, decimal billingAmount)
        : base(id)
    {
        SalesInvoiceId = salesInvoiceId;
        TimesheetId = timesheetId;
        TimesheetDetailId = timesheetDetailId;
        ActivityType = activityType;
        Description = description;
        BillingHours = billingHours;
        BillingAmount = billingAmount;
    }
}
