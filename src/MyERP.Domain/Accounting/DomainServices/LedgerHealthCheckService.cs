using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Ledger Health Check — detects GL inconsistencies.
/// Per DO-NOT: must run daily to detect GL inconsistencies.
/// Checks: unbalanced JEs, PLE vs GL drift, orphaned entries.
/// </summary>
public class LedgerHealthCheckService : DomainService
{
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<PaymentLedgerEntry, Guid> _pleRepository;
    private readonly IRepository<LedgerHealthRecord, Guid> _recordRepository;

    public LedgerHealthCheckService(
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<PaymentLedgerEntry, Guid> pleRepository,
        IRepository<LedgerHealthRecord, Guid> recordRepository)
    {
        _journalEntryRepository = journalEntryRepository;
        _pleRepository = pleRepository;
        _recordRepository = recordRepository;
    }

    /// <summary>
    /// Runs the health check and persists every detected issue as a LedgerHealthRecord.
    /// Used by the daily monitor job / manual "Run Check Now" trigger.
    /// </summary>
    public async Task<List<LedgerHealthRecord>> RunAndPersistAsync(Guid companyId)
    {
        var report = await RunHealthCheckAsync(companyId);
        var records = new List<LedgerHealthRecord>();

        foreach (var issue in report.Issues)
        {
            var record = new LedgerHealthRecord(
                GuidGenerator.Create(), companyId, issue.IssueType, issue.Severity, issue.Description)
            {
                VoucherType = issue.IssueType == "UnbalancedJE" ? "JournalEntry" : null,
                VoucherId = issue.DocumentId,
                Difference = issue.Amount,
            };
            await _recordRepository.InsertAsync(record);
            records.Add(record);
        }

        return records;
    }

    /// <summary>
    /// Runs a full ledger health check for a company.
    /// Returns a list of detected issues.
    /// </summary>
    public async Task<LedgerHealthReport> RunHealthCheckAsync(Guid companyId)
    {
        var report = new LedgerHealthReport { CompanyId = companyId, CheckedAt = DateTime.UtcNow };

        // Check 1: Unbalanced Journal Entries (Debit ≠ Credit)
        var jeQuery = await _journalEntryRepository.GetQueryableAsync();
        var postedJEs = jeQuery
            .Where(je => je.CompanyId == companyId && je.Status == Core.DocumentStatus.Posted)
            .Select(je => new { je.Id, Lines = je.Lines.Select(l => new { l.IsDebit, l.Amount }).ToList() })
            .ToList();

        foreach (var je in postedJEs)
        {
            var totalDebit = je.Lines.Where(l => l.IsDebit).Sum(l => l.Amount);
            var totalCredit = je.Lines.Where(l => !l.IsDebit).Sum(l => l.Amount);

            if (Math.Abs(totalDebit - totalCredit) > 0.01m)
            {
                report.Issues.Add(new LedgerHealthIssue
                {
                    IssueType = "UnbalancedJE",
                    Severity = "Critical",
                    Description = $"JE {je.Id} is unbalanced: DR={totalDebit}, CR={totalCredit}",
                    DocumentId = je.Id,
                    Amount = totalDebit - totalCredit,
                });
            }
        }

        // Check 2: PLE entries without matching GL (orphaned PLE)
        var pleQuery = await _pleRepository.GetQueryableAsync();
        var pleCount = pleQuery.Count(p => p.CompanyId == companyId && !p.Delinked);
        var jeCount = postedJEs.Count;

        // Simple heuristic: if PLE count vastly exceeds JE count, possible orphans
        if (pleCount > jeCount * 5 && pleCount > 100)
        {
            report.Issues.Add(new LedgerHealthIssue
            {
                IssueType = "PLECountAnomaly",
                Severity = "Warning",
                Description = $"PLE count ({pleCount}) significantly exceeds JE count ({jeCount}). Possible orphaned entries.",
            });
        }

        report.TotalChecked = postedJEs.Count;
        report.IsHealthy = !report.Issues.Any(i => i.Severity == "Critical");

        return report;
    }

    /// <summary>
    /// Reads cached Bisect Accounting Statement node summaries without swapping P&amp;L and Balance Sheet
    /// values per ERPNext PR #62147 (<c>bisect_accounting_statements.py: fetch_summary_info_from_current_node</c>),
    /// returning <c>(ProfitLossSummary, BalanceSheetSummary, Difference)</c>.
    /// </summary>
    public static (decimal ProfitLossSummary, decimal BalanceSheetSummary, decimal Difference) ResolveCachedBisectSummary(
        decimal cachedProfitLossSummary,
        decimal cachedBalanceSheetSummary)
    {
        return (
            cachedProfitLossSummary,
            cachedBalanceSheetSummary,
            Math.Abs(cachedProfitLossSummary - cachedBalanceSheetSummary));
    }

    /// <summary>
    /// Identifies active ledger vouchers whose backing document is either not submitted OR hard-deleted
    /// per ERPNext PR #59994 (<c>invalid_ledger_entries.py: identify_cancelled_vouchers</c>):
    /// returns every <c>(VoucherType, VoucherNo)</c> present in <paramref name="activeLedgerVouchers"/>
    /// that is absent from <paramref name="submittedVouchers"/>, sorted by voucher number.
    /// </summary>
    public static IReadOnlyList<(string VoucherType, string VoucherNo)> IdentifyInvalidActiveLedgerVouchers(
        IEnumerable<(string VoucherType, string VoucherNo)>? activeLedgerVouchers,
        IReadOnlySet<(string VoucherType, string VoucherNo)>? submittedVouchers)
    {
        if (activeLedgerVouchers == null)
        {
            return Array.Empty<(string, string)>();
        }

        var invalid = new HashSet<(string VoucherType, string VoucherNo)>();
        foreach (var voucher in activeLedgerVouchers)
        {
            if (submittedVouchers == null || !submittedVouchers.Contains(voucher))
            {
                invalid.Add(voucher);
            }
        }

        return invalid
            .OrderBy(v => v.VoucherType, StringComparer.Ordinal)
            .ThenBy(v => v.VoucherNo, StringComparer.Ordinal)
            .ToList();
    }
}

public class LedgerHealthReport
{
    public Guid CompanyId { get; set; }
    public DateTime CheckedAt { get; set; }
    public bool IsHealthy { get; set; }
    public int TotalChecked { get; set; }
    public List<LedgerHealthIssue> Issues { get; set; } = new();
}

public class LedgerHealthIssue
{
    public string IssueType { get; set; } = null!;
    public string Severity { get; set; } = "Warning";
    public string Description { get; set; } = null!;
    public Guid? DocumentId { get; set; }
    public decimal? Amount { get; set; }
}
