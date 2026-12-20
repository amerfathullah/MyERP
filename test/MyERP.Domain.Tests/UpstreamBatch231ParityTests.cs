using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Manufacturing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Batch 231 parity tests covering:
/// - ERPNext PR #71916 &amp; #71971: WorkOrder required qty for target (process-loss remake + whole-number UOM ceiling)
///   and production reserved qty calculation
/// - JournalEntryAppService.PostAsync: date-only Fiscal Year &amp; Accounting Period closure guards
/// - FiscalYearAppService.GetCurrentAsync: prefers open FY over closed FY covering today
/// </summary>
public class UpstreamBatch231ParityTests
{
    [Fact]
    public void WorkOrder_GetRequiredQtyForTarget_And_ProductionReservedQty_PR71916_PR71971()
    {
        // WO for 10 units with 2 process-loss units remade (targetQty = 12), BOM required = 10 -> target required = 12
        WorkOrder.GetRequiredQtyForTarget(
            requiredQty: 10m, workOrderQty: 10m, targetQty: 12m, isWholeNumberUom: false)
            .ShouldBe(12m);

        // Whole-number UOM rounds up fractional remake demand (PR #71971): 5 * 11 / 10 = 5.5 -> 6
        WorkOrder.GetRequiredQtyForTarget(
            requiredQty: 5m, workOrderQty: 10m, targetQty: 11m, isWholeNumberUom: true)
            .ShouldBe(6m);

        // Without extra target qty, required qty is returned unchanged
        WorkOrder.GetRequiredQtyForTarget(
            requiredQty: 5.5m, workOrderQty: 10m, targetQty: 10m, isWholeNumberUom: true)
            .ShouldBe(5.5m);

        // PR #71916: production reserved qty reflects remade lost material (12 - 10 transferred = 2)
        WorkOrder.GetProductionReservedQty(
            requiredQty: 10m,
            workOrderQty: 10m,
            targetQty: 12m,
            transferredQty: 10m,
            consumedQty: 10m,
            subcontractedQty: 0m,
            skipTransfer: false)
            .ShouldBe(2m);

        // Subcontracted qty caps remaining production reservation
        WorkOrder.GetProductionReservedQty(
            requiredQty: 10m,
            workOrderQty: 10m,
            targetQty: 12m,
            transferredQty: 0m,
            consumedQty: 0m,
            subcontractedQty: 11m,
            skipTransfer: false)
            .ShouldBe(1m);
    }

    [Fact]
    public async Task JournalEntryAppService_PostAsync_BlocksTimestampedLastDayOfClosedFyAndClosedPeriod()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var jeId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 31, 18, 0, 0);

        var company = new Company(companyId, "JE Close Co");
        var je = new JournalEntry(jeId, companyId, fyId, postingDate);
        je.AddLine(Guid.NewGuid(), 100m, isDebit: true);
        je.AddLine(Guid.NewGuid(), 100m, isDebit: false);

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetAsync(jeId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(je);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var closedFy = new FiscalYear(fyId, companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy }.AsQueryable()));

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<AccountingPeriod>().AsQueryable()));

        var svc = new JournalEntryAppService(
            jeRepo,
            Substitute.For<IDocumentNumberGenerator>(),
            companyRepo,
            periodRepo,
            fyRepo);

        // Timestamped Dec 31 18:00 must NOT bypass Closed FY ending Dec 31 00:00
        var fyEx = await Should.ThrowAsync<BusinessException>(() => svc.PostAsync(jeId));
        fyEx.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);

        // Open FY + Closed Accounting Period ending Dec 31 00:00 must still block Dec 31 18:00
        var openFy = new FiscalYear(fyId, companyId, "FY2026-OPEN", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { openFy }.AsQueryable()));

        var closedPeriod = new AccountingPeriod(
            Guid.NewGuid(), companyId, "Dec 2026", new DateTime(2026, 12, 1), new DateTime(2026, 12, 31));
        closedPeriod.Close();
        periodRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedPeriod }.AsQueryable()));

        var periodEx = await Should.ThrowAsync<BusinessException>(() => svc.PostAsync(jeId));
        periodEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
    }

    [Fact]
    public async Task FiscalYearAppService_GetCurrentAsync_PrefersOpenFiscalYear()
    {
        var companyId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;
        var start = new DateTime(today.Year, 1, 1);
        var end = new DateTime(today.Year, 12, 31);

        var closedNewer = new FiscalYear(Guid.NewGuid(), companyId, "FY-CLOSED", start.AddDays(1), end)
        {
            IsClosed = true,
        };
        var openOlder = new FiscalYear(Guid.NewGuid(), companyId, "FY-OPEN", start, end);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedNewer, openOlder }.AsQueryable()));

        var svc = new FiscalYearAppService(fyRepo, null!);
        var current = await svc.GetCurrentAsync(companyId);

        current.ShouldNotBeNull();
        current.Id.ShouldBe(openOlder.Id);
        current.IsClosed.ShouldBeFalse();
    }
}
