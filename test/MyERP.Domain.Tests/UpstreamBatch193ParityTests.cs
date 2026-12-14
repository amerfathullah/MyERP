using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Automation;
using MyERP.Automation.Entities;
using MyERP.Core.DomainServices;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Shared;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 193):
/// - PayrollAppService.CreateBankEntryAsync rejects group/foreign BankAccountId and skips group AccountsPayable headers
/// - MasterProductionScheduleAppService rejects foreign ParentWarehouseId, group row WarehouseId, and inverted FromDate &gt; ToDate
/// - AppointmentAppService, AttendanceAppService, and BulkTransactionLogAppService reject inverted FromDate &gt; ToDate
/// - AttendanceAppService CreateAsync/UpdateAsync reject OutTime &lt; InTime
/// </summary>
public class UpstreamBatch193ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public async Task Payroll_CreateBankEntry_RejectsGroupOrForeignBank_AndSkipsGroupSalaryPayable()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var payrollId = Guid.NewGuid();
        var groupBankId = Guid.NewGuid();
        var foreignBankId = Guid.NewGuid();
        var leafBankId = Guid.NewGuid();
        var groupPayableId = Guid.NewGuid();
        var leafPayableId = Guid.NewGuid();

        var entry = new PayrollEntry(payrollId, companyA, "PAY-001", 2026, 6, new DateTime(2026, 6, 30));
        entry.AddLine(Guid.NewGuid(), "Ali", 5000m, 550m, 650m, 20m, 80m, 10m, 10m, 120m);
        entry.Submit();

        var fy = new FiscalYear(Guid.NewGuid(), companyA, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var groupBank = new Account(groupBankId, companyA, "1100", "Banks Group", AccountType.Asset) { IsGroup = true };
        var foreignBank = new Account(foreignBankId, companyB, "1110", "Other Co Bank", AccountType.Asset);
        var leafBank = new Account(leafBankId, companyA, "1111", "Maybank", AccountType.Asset);
        var groupPayable = new Account(groupPayableId, companyA, "2100", "Salary Payables Group", AccountType.Liability)
        {
            AccountSubType = AccountSubType.AccountsPayable,
            IsGroup = true,
        };
        var leafPayable = new Account(leafPayableId, companyA, "2110", "Salary Payable", AccountType.Liability)
        {
            AccountSubType = AccountSubType.AccountsPayable,
            IsGroup = false,
        };

        var payrollRepo = Substitute.For<IRepository<PayrollEntry, Guid>>();
        payrollRepo.GetAsync(payrollId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(entry);
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { fy }.AsQueryable());
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("JE", companyA, Arg.Any<DateTime?>()).Returns("JE-0001");
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { groupBank, foreignBank, leafBank, groupPayable, leafPayable }.AsQueryable());
        accountRepo.FindAsync(groupBankId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupBank);
        accountRepo.FindAsync(foreignBankId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignBank);
        accountRepo.FindAsync(leafBankId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafBank);
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        JournalEntry? capturedJe = null;
        jeRepo.InsertAsync(Arg.Do<JournalEntry>(j => capturedJe = j), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<JournalEntry>());

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<FiscalYear, Guid>>().Returns(fyRepo);
        lazy.LazyGetRequiredService<IDocumentNumberGenerator>().Returns(numGen);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);

        var service = new PayrollAppService(
            payrollRepo,
            Substitute.For<IRepository<Employee, Guid>>(),
            Substitute.For<IRepository<SalarySlip, Guid>>(),
            Substitute.For<IRepository<SalaryComponent, Guid>>(),
            null!,
            numGen)
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateBankEntryAsync(
            new CreatePayrollBankEntryDto { PayrollEntryId = payrollId, BankAccountId = groupBankId }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateBankEntryAsync(
            new CreatePayrollBankEntryDto { PayrollEntryId = payrollId, BankAccountId = foreignBankId }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var ok = await service.CreateBankEntryAsync(
            new CreatePayrollBankEntryDto { PayrollEntryId = payrollId, BankAccountId = leafBankId });
        ok.JournalEntryNumber.ShouldBe("JE-0001");
        capturedJe.ShouldNotBeNull();
        capturedJe.Lines.ShouldContain(l => l.IsDebit && l.AccountId == leafPayableId);
        capturedJe.Lines.ShouldNotContain(l => l.AccountId == groupPayableId);
    }

    [Fact]
    public async Task MasterProductionSchedule_ValidatesWarehousesAndDateRange()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var scheduleId = Guid.NewGuid();

        var schedule = new MasterProductionSchedule(scheduleId, companyA, "MPS-001", new DateTime(2026, 6, 1), new DateTime(2026, 6, 1));
        var mpsRepo = Substitute.For<IRepository<MasterProductionSchedule, Guid>>();
        mpsRepo.GetAsync(scheduleId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(schedule);

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Warehouse(foreignWhId, companyB, "Foreign WH"));
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true });

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new MasterProductionScheduleAppService(
            mpsRepo,
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IRepository<ProductionPlan, Guid>>(),
            Substitute.For<IRepository<BillOfMaterials, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exDate = await Should.ThrowAsync<BusinessException>(() => service.GetListAsync(
            new CompanyFilteredPagedRequestDto
            {
                FromDate = new DateTime(2026, 7, 15),
                ToDate = new DateTime(2026, 7, 1),
            }));
        exDate.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var exForeignWh = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(
            new CreateMasterProductionScheduleDto
            {
                CompanyId = companyA,
                PostingDate = new DateTime(2026, 6, 1),
                FromDate = new DateTime(2026, 6, 1),
                ParentWarehouseId = foreignWhId,
            }));
        exForeignWh.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exGroupRowWh = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(
            scheduleId,
            new UpdateMasterProductionScheduleDto
            {
                PostingDate = new DateTime(2026, 6, 1),
                FromDate = new DateTime(2026, 6, 1),
                Items = new List<MasterProductionScheduleItemDto>
                {
                    new() { ItemId = Guid.NewGuid(), PlannedQty = 10m, WarehouseId = groupWhId },
                },
            }));
        exGroupRowWh.Code.ShouldBe(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock);
    }

    [Fact]
    public async Task AppointmentAttendanceAndBulkLog_RejectInvertedDateOrTimeRanges()
    {
        var from = new DateTime(2026, 8, 25);
        var to = new DateTime(2026, 8, 1);

        var appointmentService = new AppointmentAppService(
            Substitute.For<IRepository<Appointment, Guid>>(),
            Substitute.For<IRepository<AppointmentBookingSettings, Guid>>(),
            Substitute.For<IRepository<Lead, Guid>>());
        var exAppt = await Should.ThrowAsync<BusinessException>(() => appointmentService.GetListAsync(
            new GetAppointmentListDto { FromDate = from, ToDate = to }));
        exAppt.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var bulkLogService = new BulkTransactionLogAppService(
            Substitute.For<IRepository<BulkTransactionLog, Guid>>());
        var exBulk = await Should.ThrowAsync<BusinessException>(() => bulkLogService.GetListAsync(
            new GetBulkTransactionLogListDto { FromDate = from, ToDate = to }));
        exBulk.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var attendanceService = new AttendanceAppService(
            Substitute.For<IRepository<Attendance, Guid>>(),
            Substitute.For<IRepository<Employee, Guid>>());
        var exAttList = await Should.ThrowAsync<BusinessException>(() => attendanceService.GetListAsync(
            new GetAttendanceListDto { FromDate = from, ToDate = to }));
        exAttList.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var exAttTime = await Should.ThrowAsync<BusinessException>(() => attendanceService.CreateAsync(
            new CreateAttendanceDto
            {
                CompanyId = Guid.NewGuid(),
                EmployeeId = Guid.NewGuid(),
                Date = new DateTime(2026, 8, 10),
                Status = AttendanceStatus.Present,
                InTime = new DateTime(2026, 8, 10, 17, 0, 0),
                OutTime = new DateTime(2026, 8, 10, 9, 0, 0),
            }));
        exAttTime.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);
    }
}
