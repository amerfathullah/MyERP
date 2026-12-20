using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.HumanResources;
using MyERP.HumanResources.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch235ParityTests
{
    [Fact]
    public async Task SalesInvoiceTrendsAppService_GetReportAsync_IncludesTimestampedInvoicesOnFyEndDate()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var company = new Company(companyId, "Trends Co") { CurrencyCode = "MYR" };
        var fy = new FiscalYear(fyId, companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var customer = new Customer(customerId, companyId, "Acme Corp");
        var item = new Item(itemId, companyId, "ITEM-01", "Widget", ItemType.Goods);

        // Timestamped invoice on Dec 31 16:45 — must NOT be dropped by midnight FY EndDate!
        var invoice = new SalesInvoice(
            Guid.NewGuid(), companyId, customerId, "SINV-2026-999",
            new DateTime(2026, 12, 31, 16, 45, 0));
        invoice.AddItem(itemId, "Widget", 2m, 150m, 0m);
        invoice.Submit();

        var invoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invoiceRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { invoice }.AsQueryable()));

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.FindAsync(fyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(fy);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var service = new SalesInvoiceTrendsAppService(invoiceRepo, customerRepo, itemRepo, fyRepo, companyRepo);

        var report = await service.GetReportAsync(new SalesInvoiceTrendsRequestDto
        {
            CompanyId = companyId,
            FiscalYearId = fyId,
            Period = "Yearly",
            BasedOn = "Customer",
        });

        report.Rows.Count.ShouldBe(1);
        report.TotalRow.TotalAmount.ShouldBe(300m);
        report.TotalRow.TotalQty.ShouldBe(2m);
    }

    [Fact]
    public async Task EmployeeLifecycleManager_GetHolidayListForEmployeeAsync_MatchesTimestampedShiftStartOnSameDay()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var shiftTypeId = Guid.NewGuid();
        var shiftHolidayListId = Guid.NewGuid();

        var employee = new Employee(employeeId, companyId, "EMP-001", "Alice");
        var shiftType = new ShiftType(shiftTypeId, companyId, "Night Shift", new TimeSpan(22, 0, 0), new TimeSpan(6, 0, 0))
        {
            HolidayListId = shiftHolidayListId
        };
        var assignment = new ShiftAssignment(Guid.NewGuid(), companyId, employeeId, shiftTypeId, new DateTime(2026, 6, 1))
        {
            StartDate = new DateTime(2026, 6, 1, 8, 30, 0),
            EndDate = new DateTime(2026, 6, 30),
            Status = ShiftAssignmentStatus.Active
        };
        var holidayList = new HolidayList(shiftHolidayListId, companyId, "Night Holidays", 2026);

        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(employeeId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(employee);

        var saRepo = Substitute.For<IRepository<ShiftAssignment, Guid>>();
        saRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { assignment }.AsQueryable()));

        var stRepo = Substitute.For<IRepository<ShiftType, Guid>>();
        stRepo.FindAsync(shiftTypeId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(shiftType);

        var hlRepo = Substitute.For<IRepository<HolidayList, Guid>>();
        hlRepo.WithDetailsAsync(Arg.Any<Expression<Func<HolidayList, object>>[]>())
            .Returns(Task.FromResult(new[] { holidayList }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<HolidayList, Guid>>().Returns(hlRepo);
        lazyProvider.LazyGetService<IRepository<ShiftAssignment, Guid>>().Returns(saRepo);
        lazyProvider.LazyGetService<IRepository<ShiftType, Guid>>().Returns(stRepo);

        var manager = new EmployeeLifecycleManager(
            empRepo,
            Substitute.For<IRepository<LeaveApplication, Guid>>(),
            Substitute.For<IRepository<PayrollEntryLine, Guid>>(),
            Substitute.For<IRepository<Attendance, Guid>>())
        {
            LazyServiceProvider = lazyProvider
        };

        // StartDate with 08:30 timestamp on June 1 must still match asOn = June 1
        var resolved = await manager.GetHolidayListForEmployeeAsync(employeeId, raiseException: false, asOn: new DateTime(2026, 6, 1));
        resolved.ShouldNotBeNull();
        resolved!.Id.ShouldBe(shiftHolidayListId);
    }

    [Fact]
    public void LeaveAllocation_And_LoyaltyPointEntry_DateOnlyExpiryChecks()
    {
        var today = DateTime.UtcNow.Date;
        var allocToday = new LeaveAllocation(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), today.AddMonths(-6), today.AddMonths(6), 14m)
        {
            CarryForwardDays = 5m,
            CarryForwardExpiryDate = today.AddHours(10)
        };
        allocToday.EffectiveCarryForwardDays.ShouldBe(5m);

        var allocYesterday = new LeaveAllocation(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), today.AddMonths(-6), today.AddMonths(6), 14m)
        {
            CarryForwardDays = 5m,
            CarryForwardExpiryDate = today.AddDays(-1).AddHours(23)
        };
        allocYesterday.EffectiveCarryForwardDays.ShouldBe(0m);

        var pointsToday = new LoyaltyPointEntry(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100, today.AddDays(-10), expiryDate: today);
        pointsToday.IsExpired.ShouldBeFalse();

        var pointsYesterday = new LoyaltyPointEntry(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100, today.AddDays(-10), expiryDate: today.AddDays(-1).AddHours(23));
        pointsYesterday.IsExpired.ShouldBeTrue();
    }
}
