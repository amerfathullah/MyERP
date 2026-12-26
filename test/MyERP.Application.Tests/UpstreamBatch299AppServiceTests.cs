using System;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Notification.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch299AppServiceTests
{
    #region PRs #69787, #69788, #69789 — AR/AP Aging Report Server-Side Filter Validation

    [Fact]
    public async Task AgingReport_RejectsEmptyCompanyId_AndInvalidAgeingOptions()
    {
        var companyId = Guid.NewGuid();
        var appService = new AgingReportAppService(
            null!,
            Substitute.For<IRepository<AppNotification, Guid>>());

        // Missing CompanyId
        await Should.ThrowAsync<BusinessException>(() => appService.GetReceivablesAgingAsync(new AgingReportRequestDto
        {
            CompanyId = Guid.Empty
        }));
        await Should.ThrowAsync<BusinessException>(() => appService.GetPayablesAgingAsync(new AgingReportRequestDto
        {
            CompanyId = Guid.Empty
        }));

        // Invalid AgeingBasedOn
        await Should.ThrowAsync<BusinessException>(() => appService.GetReceivablesAgingAsync(new AgingReportRequestDto
        {
            CompanyId = companyId,
            AgeingBasedOn = "Unknown Field"
        }));

        // Invalid CalculateAgeingWith
        await Should.ThrowAsync<BusinessException>(() => appService.GetPayablesAgingAsync(new AgingReportRequestDto
        {
            CompanyId = companyId,
            CalculateAgeingWith = "Yesterday"
        }));

        // Valid combinations pass filter validation
        Should.NotThrow(() => AgingReportAppService.ValidateAgingReportFilters(new AgingReportRequestDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 1, 1),
            ToDate = new DateTime(2026, 12, 31),
            AgeingBasedOn = "Supplier Invoice Date",
            CalculateAgeingWith = "Report Date"
        }));
        Should.NotThrow(() => AgingReportAppService.ValidateAgingReportFilters(new AgingReportRequestDto
        {
            CompanyId = companyId,
            AgeingBasedOn = "Posting Date",
            CalculateAgeingWith = "Today Date"
        }));
    }

    #endregion
}
