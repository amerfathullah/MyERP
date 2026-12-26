using System;
using Volo.Abp;
using Volo.Abp.Domain.Entities;

namespace MyERP.Sales.Entities;

/// <summary>
/// Tender taken at the counter for a POS sale, one row per payment mode.
/// Maps to ERPNext accounts/doctype/sales_invoice_payment. <see cref="Amount"/> is the gross amount
/// handed over in invoice currency; change returned to the customer is on
/// <see cref="SalesInvoice.ChangeAmount"/> and is deducted from the cash row when a shift is reconciled.
/// </summary>
public class SalesInvoicePayment : Entity<Guid>
{
    public Guid SalesInvoiceId { get; set; }
    public int Idx { get; set; }

    /// <summary>Null when the tender name matched no Mode of Payment master.</summary>
    public Guid? ModeOfPaymentId { get; set; }
    public string ModeName { get; set; } = null!;

    /// <summary>Cash, Bank or General (copied from the Mode of Payment).</summary>
    public string Type { get; set; } = "Cash";
    public decimal Amount { get; set; }

    protected SalesInvoicePayment() { }

    public SalesInvoicePayment(Guid id, Guid salesInvoiceId, Guid? modeOfPaymentId, string modeName, string type, decimal amount)
        : base(id)
    {
        SalesInvoiceId = salesInvoiceId;
        ModeOfPaymentId = modeOfPaymentId;
        ModeName = Check.NotNullOrWhiteSpace(modeName, nameof(modeName), maxLength: 100);
        Type = type;
        Amount = amount;
    }
}
