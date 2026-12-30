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
        PostingDate = (postingDate ?? MalaysiaTime.Now).Date;
        PostingTime = postingTime ?? (postingDate ?? MalaysiaTime.Now);
        TenantId = tenantId;
    }

    /// <summary>
    /// Adds a payment mode with expected and actual amounts for reconciliation.
    /// Difference = ClosingAmount - ExpectedAmount (variance).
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
        GrandTotal += grandTotal;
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

    /// <summary>
    /// Validates before submit or retry that all POS/Sales Invoices created during the POS session
    /// are included in this closing entry per ERPNext PR #62494 (<c>pos_closing_entry.py: validate_session_invoices_are_included</c>).
    /// Lists up to 10 missing invoice numbers plus an overflow count.
    /// </summary>
    public static void ValidateSessionInvoicesIncluded(
        IReadOnlySet<string>? includedInvoiceNumbers,
        IReadOnlyList<string>? sessionInvoiceNumbers)
    {
        if (sessionInvoiceNumbers == null || sessionInvoiceNumbers.Count == 0)
        {
            return;
        }

        var missing = sessionInvoiceNumbers
            .Where(inv => !string.IsNullOrWhiteSpace(inv) && (includedInvoiceNumbers == null || !includedInvoiceNumbers.Contains(inv)))
            .ToList();

        if (missing.Count == 0)
        {
            return;
        }

        var listed = string.Join(", ", missing.Take(10));
        if (missing.Count > 10)
        {
            listed += $" and {missing.Count - 10} more";
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("missingCount", missing.Count)
            .WithData("detail", $"Missing session invoices in POS Closing Entry: {listed}.");
    }

    /// <summary>
    /// Resolves the POS Closing Entry status after a background consolidation/unconsolidation merge failure
    /// per ERPNext PR #62494 (<c>pos_invoice_merge_log.py: set_closing_entry_status_after_failure</c>):
    /// returns <c>null</c> for drafts (<c>docStatus == 0</c>), keeps <see cref="PosClosingStatus.Failed"/>
    /// when a cancellation merge fails (<c>docStatus == 2</c>) so retry remains available, and uses
    /// <paramref name="fallbackStatus"/> otherwise.
    /// </summary>
    public static PosClosingStatus? ResolveStatusAfterMergeFailure(int docStatus, PosClosingStatus fallbackStatus)
    {
        if (docStatus <= 0)
        {
            return null;
        }

        return docStatus == 2 ? PosClosingStatus.Failed : fallbackStatus;
    }

    /// <summary>
    /// Rejects calling retry on any POS Closing Entry that is Draft (<c>docStatus == 0</c>) or not in
    /// <see cref="PosClosingStatus.Failed"/> per ERPNext PR #62494 (<c>pos_closing_entry.py: retry</c>).
    /// </summary>
    public static void ValidateCanRetryFailedEntry(int docStatus, PosClosingStatus status)
    {
        if (docStatus <= 0 || status != PosClosingStatus.Failed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Only a POS Closing Entry with status Failed can be retried");
        }
    }

    /// <summary>
    /// Blocks switching <c>POS Settings.invoice_type</c> to <c>Sales Invoice</c> while any submitted
    /// POS Invoices remain unconsolidated per ERPNext PR #62495
    /// (<c>pos_settings.py: validate_unconsolidated_pos_invoices</c>).
    /// </summary>
    public static void ValidateCanSwitchPosInvoiceTypeToSalesInvoice(
        string? targetInvoiceType,
        IEnumerable<string>? unconsolidatedPosInvoiceNumbers)
    {
        var normalized = targetInvoiceType?.Trim() ?? string.Empty;
        if (!string.Equals(normalized, "Sales Invoice", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalized, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var pending = unconsolidatedPosInvoiceNumbers?
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Take(10)
            .ToList();
        if (pending == null || pending.Count == 0)
        {
            return;
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("unconsolidatedCount", pending.Count)
            .WithData("detail",
                $"Invoice Type cannot be changed to Sales Invoice while POS Invoices {string.Join(", ", pending)} are not consolidated. Consolidate them with a POS Closing Entry or a POS Invoice Merge Log first.");
    }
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
    /// <summary>
    /// Actual - Expected, same sign as ERPNext (pos_closing_entry.js) and the closing form.
    /// Negative = drawer short, positive = overage.
    /// </summary>
    public decimal Difference => ClosingAmount - ExpectedAmount;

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
