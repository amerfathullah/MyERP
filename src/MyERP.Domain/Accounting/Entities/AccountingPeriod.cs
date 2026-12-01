using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Accounting Period — controls which document types are allowed to post in a given date range.
/// Per ERPNext: each period has a list of closed document types.
/// A doctype NOT in the closed list is unaffected by the period closure.
/// Users with the exempted role can bypass the closure check entirely.
/// ERPNext protects 18 doctypes: Sales Invoice, Purchase Invoice, Journal Entry, Payment Entry,
/// Bank Transaction, Stock Entry, Purchase Receipt, Delivery Note, Sales Order, Purchase Order,
/// Quotation, Material Request, Payroll Entry, Asset, Period Closing Voucher, etc.
/// </summary>
public class AccountingPeriod : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string PeriodName { get; set; } = null!;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }

    /// <summary>If true, this period is closed for document types in ClosedDocumentTypes list.</summary>
    public bool IsClosed { get; set; }

    /// <summary>If true, this accounting period is disabled and no document closure rules apply (ERPNext PR #49911 / commit bd928e0d56).</summary>
    public bool IsDisabled { get; set; }

    /// <summary>Role that can bypass the period closure check.</summary>
    public string? ExemptedRole { get; set; }

    /// <summary>
    /// Comma-separated list of document types that are closed in this period.
    /// E.g., "SalesInvoice,PurchaseInvoice,JournalEntry,PaymentEntry"
    /// If empty/null when IsClosed=true, ALL document types are blocked (legacy blanket closure).
    /// </summary>
    public string? ClosedDocumentTypes { get; set; }

    protected AccountingPeriod() { }

    public AccountingPeriod(Guid id, Guid companyId, string periodName, DateTime startDate, DateTime endDate, Guid? tenantId = null)
        : base(id)
    {
        if (startDate > endDate)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Start Date cannot be after End Date.");

        CompanyId = companyId;
        PeriodName = Check.NotNullOrWhiteSpace(periodName, nameof(periodName), 100);
        StartDate = startDate;
        EndDate = endDate;
        TenantId = tenantId;
    }

    public void Close()
    {
        IsClosed = true;
    }

    public void Reopen()
    {
        IsClosed = false;
    }

    public void Disable()
    {
        IsDisabled = true;
    }

    public void Enable()
    {
        IsDisabled = false;
    }

    /// <summary>Add a document type to the closed list.</summary>
    public void CloseDocumentType(string documentType)
    {
        var types = GetClosedDocumentTypesList();
        if (!types.Contains(documentType, StringComparer.OrdinalIgnoreCase))
        {
            types.Add(documentType);
            ClosedDocumentTypes = string.Join(",", types);
        }
        IsClosed = true;
    }

    /// <summary>Remove a document type from the closed list.</summary>
    public void ReopenDocumentType(string documentType)
    {
        var types = GetClosedDocumentTypesList();
        types.RemoveAll(t => t.Equals(documentType, StringComparison.OrdinalIgnoreCase));
        ClosedDocumentTypes = types.Count > 0 ? string.Join(",", types) : null;
        if (types.Count == 0) IsClosed = false;
    }

    /// <summary>Check if a specific document type is closed in this period.</summary>
    public bool IsClosedForDocumentType(string documentType)
    {
        if (IsDisabled || !IsClosed) return false;

        // Blanket closure: ClosedDocumentTypes is null/empty → ALL types blocked
        if (string.IsNullOrWhiteSpace(ClosedDocumentTypes)) return true;

        var types = GetClosedDocumentTypesList();
        return types.Any(t => t.Equals(documentType, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Check if a posting date falls within this period.</summary>
    public bool ContainsDate(DateTime postingDate)
    {
        return postingDate >= StartDate && postingDate <= EndDate;
    }

    /// <summary>
    /// Validates that this active accounting period does not overlap any other active accounting period
    /// for the same company. Disabled periods (both this period and existing ones) are ignored
    /// per ERPNext PR #69993 (<c>AccountingPeriod.validate_overlap</c>).
    /// </summary>
    public void ValidateNoOverlap(IEnumerable<AccountingPeriod> existingPeriods)
    {
        if (IsDisabled || existingPeriods == null)
            return;

        var overlapping = existingPeriods.FirstOrDefault(p =>
            p.Id != Id
            && p.CompanyId == CompanyId
            && !p.IsDisabled
            && p.StartDate.Date <= EndDate.Date
            && p.EndDate.Date >= StartDate.Date);

        if (overlapping != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail",
                    $"Accounting Period '{PeriodName}' ({StartDate:yyyy-MM-dd} to {EndDate:yyyy-MM-dd}) overlaps with '{overlapping.PeriodName}' ({overlapping.StartDate:yyyy-MM-dd} to {overlapping.EndDate:yyyy-MM-dd}).");
        }
    }

    private List<string> GetClosedDocumentTypesList()
    {
        if (string.IsNullOrWhiteSpace(ClosedDocumentTypes))
            return new List<string>();
        return ClosedDocumentTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
}
