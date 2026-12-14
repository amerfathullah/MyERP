using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Notification.Entities;
using MyERP.Notification;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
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

    public async Task<AgingReportDto> GetReceivablesAgingAsync(AgingReportRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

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
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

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
}
