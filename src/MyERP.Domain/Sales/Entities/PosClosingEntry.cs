using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// POS Closing Entry — aggregates POS Invoices for a cashier shift.
/// Maps to ERPNext accounts/doctype/pos_closing_entry.
/// Flow: POS Opening → POS Invoices (during shift) → POS Closing → Consolidated SI.
/// Per DO-NOT: posting_date always overridden to now(), cannot backdate.
/// </summary>
public class PosClosingEntry : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public Guid PosProfileId { get; set; }
    public Guid PosOpeningEntryId { get; set; }
    public Guid UserId { get; set; }

    /// <summary>Posting date (defaults to UtcNow.Date; supports backdated session closing per PR #63506 / fa940f8e71).</summary>
    public DateTime PostingDate { get; set; }
    public DateTime PostingTime { get; set; }

    /// <summary>Net total across all POS invoices in this shift.</summary>
    public decimal GrandTotal { get; set; }
    /// <summary>Total quantity of items sold.</summary>
    public decimal NetTotal { get; set; }
    /// <summary>Total taxes collected.</summary>
    public decimal TotalTaxes { get; set; }

    public PosClosingStatus Status { get; private set; } = PosClosingStatus.Draft;

    /// <summary>Error message when consolidation fails (Status=Failed).</summary>
    public string? ErrorMessage { get; private set; }

    /// <summary>Consolidated Sales Invoice ID created on submit.</summary>
    public Guid? ConsolidatedSalesInvoiceId { get; set; }

    private readonly List<PosClosingPayment> _payments = new();
    public IReadOnlyList<PosClosingPayment> Payments => _payments.AsReadOnly();

    private readonly List<PosClosingInvoice> _invoices = new();
    public IReadOnlyList<PosClosingInvoice> Invoices => _invoices.AsReadOnly();

    protected PosClosingEntry() { }

    public PosClosingEntry(Guid id, Guid companyId, Guid posProfileId, Guid posOpeningEntryId,
        Guid userId, Guid? tenantId = null, DateTime? postingDate = null, DateTime? postingTime = null) : base(id)
    {
        CompanyId = companyId;
        PosProfileId = posProfileId;
        PosOpeningEntryId = posOpeningEntryId;
        UserId = userId;
        // Per ERPNext PR #63506 / commit fa940f8e71: allow backdated POS sessions
        PostingDate = (postingDate ?? DateTime.UtcNow).Date;
        PostingTime = postingTime ?? (postingDate ?? DateTime.UtcNow);
        TenantId = tenantId;
    }

    /// <summary>
    /// Adds a payment mode with expected and actual amounts for reconciliation.
    /// Difference = ExpectedAmount - ClosingAmount (variance).
    /// </summary>
    public void AddPayment(Guid modeOfPaymentId, string modeName, decimal expectedAmount, decimal closingAmount)
    {
        if (Status != PosClosingStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _payments.Add(new PosClosingPayment(Guid.NewGuid(), Id, modeOfPaymentId, modeName, expectedAmount, closingAmount));
    }

    /// <summary>
    /// Links a POS Invoice to this closing entry.
    /// </summary>
    public void AddInvoice(Guid posInvoiceId, string invoiceNumber, decimal grandTotal)
    {
        if (Status != PosClosingStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _invoices.Add(new PosClosingInvoice(Guid.NewGuid(), Id, posInvoiceId, invoiceNumber, grandTotal));
    }

    public void Submit()
    {
        if (Status != PosClosingStatus.Draft || !_invoices.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Recalculate totals from linked invoices
        GrandTotal = _invoices.Sum(i => i.GrandTotal);
        Status = PosClosingStatus.Submitted;
    }

    public void Cancel()
    {
        // Per PR #57203: Failed entries can be cancelled without cancellability check
        if (Status != PosClosingStatus.Submitted && Status != PosClosingStatus.Failed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = PosClosingStatus.Cancelled;
    }

    /// <summary>
    /// Marks this entry as Failed (consolidation error during submit).
    /// Failed entries can be retried or cancelled.
    /// </summary>
    public void MarkFailed(string? errorMessage = null)
    {
        if (Status != PosClosingStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = PosClosingStatus.Failed;
        ErrorMessage = errorMessage;
    }

    /// <summary>
    /// Retries consolidation on a Failed entry.
    /// </summary>
    public void Retry()
    {
        if (Status != PosClosingStatus.Failed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = PosClosingStatus.Submitted;
        ErrorMessage = null;
    }

    /// <summary>Total variance across all payment modes.</summary>
    public decimal TotalDifference => _payments.Sum(p => p.Difference);

    /// <summary>
    /// Returns true when a submitted POS Closing Entry is stuck in queue (background merge worker
    /// stopped before finishing consolidation) per ERPNext PR #71106 (<c>pos_closing_entry.py</c>).
    /// </summary>
    public bool IsStuckInQueue(bool isMergeJobRunning, bool hasCompletedConsolidation) =>
        Status == PosClosingStatus.Submitted && !isMergeJobRunning && !hasCompletedConsolidation;

    /// <summary>
    /// Returns true when the closing entry may be retried: either in <see cref="PosClosingStatus.Failed"/>
    /// or submitted and stuck in queue (<see cref="IsStuckInQueue"/>) per ERPNext PR #71106.
    /// </summary>
    public bool CanRetry(bool isMergeJobRunning, bool hasCompletedConsolidation) =>
        Status == PosClosingStatus.Failed || IsStuckInQueue(isMergeJobRunning, hasCompletedConsolidation);
}

public class PosClosingPayment : CreationAuditedEntity<Guid>
{
    public Guid PosClosingEntryId { get; set; }
    public Guid ModeOfPaymentId { get; set; }
    public string ModeName { get; set; } = null!;
    /// <summary>System-calculated expected amount from POS invoices.</summary>
    public decimal ExpectedAmount { get; set; }
    /// <summary>Actual counted amount entered by cashier.</summary>
    public decimal ClosingAmount { get; set; }
    /// <summary>Expected - Actual. Positive = short, Negative = overage.</summary>
    public decimal Difference => ExpectedAmount - ClosingAmount;

    protected PosClosingPayment() { }
    public PosClosingPayment(Guid id, Guid closingEntryId, Guid modeOfPaymentId, string modeName,
        decimal expectedAmount, decimal closingAmount) : base(id)
    {
        PosClosingEntryId = closingEntryId;
        ModeOfPaymentId = modeOfPaymentId;
        ModeName = modeName;
        ExpectedAmount = expectedAmount;
        ClosingAmount = closingAmount;
    }
}

public class PosClosingInvoice : CreationAuditedEntity<Guid>
{
    public Guid PosClosingEntryId { get; set; }
    public Guid PosInvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = null!;
    public decimal GrandTotal { get; set; }

    protected PosClosingInvoice() { }
    public PosClosingInvoice(Guid id, Guid closingEntryId, Guid posInvoiceId, string invoiceNumber, decimal grandTotal) : base(id)
    {
        PosClosingEntryId = closingEntryId;
        PosInvoiceId = posInvoiceId;
        InvoiceNumber = invoiceNumber;
        GrandTotal = grandTotal;
    }
}

public enum PosClosingStatus
{
    Draft = 0,
    Submitted = 1,
    Cancelled = 2,
    Failed = 3,
}
