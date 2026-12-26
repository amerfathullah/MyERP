using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Notification.Entities;
using MyERP.Notification;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.SalesInvoices.Default)]
public class AgingReportAppService : ApplicationService, IAgingReportAppService
{
    private readonly AgingBucketService _agingService;
    private readonly IRepository<AppNotification, Guid> _notificationRepo;

    public AgingReportAppService(
        AgingBucketService agingService,
        IRepository<AppNotification, Guid> notificationRepo)
    {
        _agingService = agingService;
        _notificationRepo = notificationRepo;
    }

    private static readonly HashSet<string> AllowedAgeingBasedOn = new(StringComparer.OrdinalIgnoreCase)
    {
        "Posting Date",
        "Due Date",
        "Supplier Invoice Date"
    };

    private static readonly HashSet<string> AllowedCalculateAgeingWith = new(StringComparer.OrdinalIgnoreCase)
    {
        "Report Date",
        "Today Date"
    };

    /// <summary>
    /// Validates mandatory and allowed server-side filters for Accounts Receivable / Payable Aging reports
    /// per ERPNext PRs #69787, #69788, #69789: Company required, FromDate &lt;= ToDate, valid AgeingBasedOn
    /// and CalculateAgeingWith options.
    /// </summary>
    public static void ValidateAgingReportFilters(AgingReportRequestDto input)
    {
        if (input == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Report filters are required.");
        }

        if (input.CompanyId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "companyId")
                .WithData("detail", "Company is required.");
        }

        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        if (!string.IsNullOrWhiteSpace(input.AgeingBasedOn) && !AllowedAgeingBasedOn.Contains(input.AgeingBasedOn.Trim()))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "ageingBasedOn")
                .WithData("value", input.AgeingBasedOn)
                .WithData("detail", "Ageing Based On must be Posting Date, Due Date, or Supplier Invoice Date.");
        }

        if (!string.IsNullOrWhiteSpace(input.CalculateAgeingWith) && !AllowedCalculateAgeingWith.Contains(input.CalculateAgeingWith.Trim()))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "calculateAgeingWith")
                .WithData("value", input.CalculateAgeingWith)
                .WithData("detail", "Calculate Ageing With must be Report Date or Today Date.");
        }
    }

    public async Task<AgingReportDto> GetReceivablesAgingAsync(AgingReportRequestDto input)
    {
        ValidateAgingReportFilters(input);

        var calculateAgeingWith = string.Equals(input.CalculateAgeingWith, "Today Date", StringComparison.OrdinalIgnoreCase)
            ? "Today Date"
            : "Report Date";
        var asOfDate = calculateAgeingWith == "Today Date"
            ? DateTime.UtcNow.Date
            : (input.AsOfDate ?? DateTime.UtcNow.Date);
        var ageingBasedOn = string.Equals(input.AgeingBasedOn, "Posting Date", StringComparison.OrdinalIgnoreCase)
            ? "Posting Date"
            : "Due Date";

        var report = await _agingService.CalculateReceivablesAgingAsync(
            input.CompanyId,
            asOfDate,
            calculateAgeingWith: calculateAgeingWith,
            ageingBasedOn: ageingBasedOn,
            partyId: input.PartyId,
            fromDate: input.FromDate,
            toDate: input.ToDate,
            partyGroupId: input.PartyGroupId,
            includeRevaluationJournals: input.IncludeRevaluationJournals);
        return MapToDto(report);
    }

    public async Task<AgingReportDto> GetPayablesAgingAsync(AgingReportRequestDto input)
    {
        ValidateAgingReportFilters(input);

        var calculateAgeingWith = string.Equals(input.CalculateAgeingWith, "Today Date", StringComparison.OrdinalIgnoreCase)
            ? "Today Date"
            : "Report Date";
        var asOfDate = calculateAgeingWith == "Today Date"
            ? DateTime.UtcNow.Date
            : (input.AsOfDate ?? DateTime.UtcNow.Date);
        var ageingBasedOn = string.Equals(input.AgeingBasedOn, "Posting Date", StringComparison.OrdinalIgnoreCase)
            ? "Posting Date"
            : "Due Date";

        var report = await _agingService.CalculatePayablesAgingAsync(
            input.CompanyId,
            asOfDate,
            calculateAgeingWith: calculateAgeingWith,
            ageingBasedOn: ageingBasedOn,
            partyId: input.PartyId,
            fromDate: input.FromDate,
            toDate: input.ToDate,
            partyGroupId: input.PartyGroupId,
            includeRevaluationJournals: input.IncludeRevaluationJournals);
        return MapToDto(report);
    }

    private static AgingReportDto MapToDto(AgingReport report)
    {
        var bucketLabels = new string[report.BucketRanges.Length + 1];
        for (int i = 0; i < report.BucketRanges.Length + 1; i++)
        {
            if (i == 0) bucketLabels[i] = $"0-{report.BucketRanges[0]}";
            else if (i < report.BucketRanges.Length)
                bucketLabels[i] = $"{report.BucketRanges[i - 1] + 1}-{report.BucketRanges[i]}";
            else bucketLabels[i] = $"{report.BucketRanges[^1] + 1}+";
        }

        return new AgingReportDto
        {
            ReportType = report.ReportType,
            AsOfDate = report.AsOfDate,
            CalculateAgeingWith = report.CalculateAgeingWith,
            AgeingBasedOn = report.AgeingBasedOn,
            BucketLabels = bucketLabels,
            BucketTotals = report.BucketTotals,
            NotYetDueAmount = report.NotYetDueAmount,
            TotalOutstanding = report.TotalOutstanding,
            InvoiceCount = report.InvoiceCount,
            IncludeRevaluationJournals = report.IncludeRevaluationJournals,
            Details = report.Details.Select(d => new AgingDetailEntryDto
            {
                PartyId = d.PartyId,
                PartyName = d.PartyName,
                PartyGroupId = d.PartyGroupId,
                PartyGroupName = d.PartyGroupName,
                DocumentId = d.DocumentId,
                DocumentNumber = d.DocumentNumber,
                PostingDate = d.PostingDate,
                DueDate = d.DueDate,
                OutstandingAmount = d.OutstandingAmount,
                AgeDays = d.AgeDays,
                BucketLabel = d.BucketLabel,
                CostCenterId = d.CostCenterId,
                CostCenterName = d.CostCenterName,
            }).OrderBy(d => d.PartyName).ThenByDescending(d => d.AgeDays).ToArray(),
            PartySummaries = report.PartySummaries.Select(p => new AgingPartySummaryDto
            {
                PartyId = p.PartyId,
                PartyName = p.PartyName,
                PartyGroupId = p.PartyGroupId,
                PartyGroupName = p.PartyGroupName,
                InvoicedAmount = p.InvoicedAmount,
                PaidAmount = p.PaidAmount,
                CreditNoteAmount = p.CreditNoteAmount,
                OutstandingAmount = p.OutstandingAmount,
                AdvanceAmount = p.AdvanceAmount,
                NotYetDueAmount = p.NotYetDueAmount,
                BucketTotals = p.BucketTotals,
                TotalDue = p.TotalDue,
                InvoiceCount = p.InvoiceCount,
            }).OrderBy(p => p.PartyName).ToArray(),
        };
    }

    /// <summary>
    /// Sends an on-demand payment reminder notification for a specific party.
    /// Per ERPNext: creates notification visible to accounts/collections team.
    /// </summary>
    [Authorize(MyERPPermissions.Dunnings.Create)]
    public async Task<bool> SendPaymentReminderAsync(SendPaymentReminderInput input)
    {
        var userId = CurrentUser.Id ?? Guid.Empty;
        if (userId == Guid.Empty) return false;

        var notification = new AppNotification(
            GuidGenerator.Create(),
            userId,
            $"Payment reminder sent to {input.PartyName}",
            CurrentTenant.Id
        );
        notification.Body = $"Overdue amount: {input.OverdueAmount:N2} ({input.InvoiceCount} invoice(s)). Reminder initiated manually from Aging Report.";
        notification.Severity = NotificationSeverity.Warning;

        await _notificationRepo.InsertAsync(notification);
        return true;
    }

    private static readonly Dictionary<string, string> DefaultPartyTypeAccountTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Customer"] = "Receivable",
            ["Student"] = "Receivable",
            ["Patient"] = "Receivable",
            ["Member"] = "Receivable",
            ["Supplier"] = "Payable",
            ["Employee"] = "Payable",
            ["Shareholder"] = "Payable",
        };

    /// <summary>
    /// Validates that a consolidated AR/AP report's <paramref name="partyType"/> filter belongs to the
    /// report's <paramref name="reportAccountType"/> (<c>Receivable</c> or <c>Payable</c>) on the server
    /// per ERPNext PR #71531 (<c>consolidated_accounts_receivable.validate_party_type</c> &amp;
    /// <c>consolidated_accounts_receivable_summary.py</c>).
    /// </summary>
    public static void ValidateConsolidatedReportPartyType(
        string? partyType,
        string reportAccountType,
        IReadOnlyDictionary<string, string>? partyTypeAccountTypeMap = null)
    {
        if (string.IsNullOrWhiteSpace(partyType))
        {
            return;
        }

        var trimmedPartyType = partyType.Trim();
        var map = partyTypeAccountTypeMap ?? DefaultPartyTypeAccountTypes;
        var matched = map.TryGetValue(trimmedPartyType, out var actualAccountType)
            && string.Equals(actualAccountType, reportAccountType, StringComparison.OrdinalIgnoreCase);

        if (!matched)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("partyType", trimmedPartyType)
                .WithData("accountType", reportAccountType)
                .WithData("detail", $"{trimmedPartyType} is not a Party Type with the account type {reportAccountType}.");
        }
    }

    /// <summary>
    /// Appends a consolidated AR/AP report group, its optional single-currency subtotal row, and a blank
    /// group separator row per ERPNext PR #64154 (<c>consolidated_accounts_receivable.py</c>):
    /// when a group spans multiple currencies, the subtotal row is skipped but the blank separator row
    /// is still appended whenever grouping/subtotals are active.
    /// </summary>
    public static void AppendConsolidatedGroupWithSeparator<TRow>(
        List<TRow> target,
        IReadOnlyList<TRow> groupRows,
        Func<IReadOnlyList<TRow>, IEnumerable<string?>> getCurrencies,
        Func<IReadOnlyList<TRow>, TRow>? buildSubtotal,
        Func<TRow> buildBlankSeparator)
    {
        if (target == null || groupRows == null || groupRows.Count == 0)
        {
            return;
        }

        target.AddRange(groupRows);
        if (buildSubtotal == null)
        {
            return;
        }

        var distinctCurrencies = new HashSet<string>(
            (getCurrencies(groupRows) ?? Array.Empty<string?>())
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c!.Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (distinctCurrencies.Count <= 1)
        {
            target.Add(buildSubtotal(groupRows));
        }

        target.Add(buildBlankSeparator());
    }
}
