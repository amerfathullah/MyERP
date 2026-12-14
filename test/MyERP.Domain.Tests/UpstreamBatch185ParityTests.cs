using System;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 185):
/// - ItemGroupAppService: reject group DefaultIncomeAccountId and DefaultExpenseAccountId.
/// - AttendanceAppService, LeaveAppService, LeaveAllocationAppService, LoanAppService,
///   ShiftAssignmentAppService: reject cross-company EmployeeId and inverted date ranges.
/// </summary>
public class UpstreamBatch185ParityTests
{
    [Fact]
    public async Task ItemGroupCreate_RejectsGroupIncomeAndExpenseAccounts()
    {
        var companyId = Guid.NewGuid();
        var groupIncomeId = Guid.NewGuid();
        var groupExpenseId = Guid.NewGuid();

        var groupIncome = new Account(groupIncomeId, companyId, "4000", "Sales Group", AccountType.Revenue) { IsGroup = true };
        var groupExpense = new Account(groupExpenseId, companyId, "5000", "COGS Group", AccountType.Expense) { IsGroup = true };

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupIncomeId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupIncome);
        accountRepo.FindAsync(groupExpenseId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupExpense);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new ItemGroupAppService(Substitute.For<IRepository<ItemGroup, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exInc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateItemGroupDto
        {
            Name = "Electronics",
            DefaultIncomeAccountId = groupIncomeId,
        }));
        exInc.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exExp = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateItemGroupDto
        {
            Name = "Electronics",
            DefaultExpenseAccountId = groupExpenseId,
        }));
        exExp.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task AttendanceCreate_RejectsForeignCompanyEmployee()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var empId = Guid.NewGuid();

        var foreignEmployee = new Employee(empId, companyB, "EMP-B", "Siti");
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(empId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignEmployee);

        var service = new AttendanceAppService(Substitute.For<IRepository<Attendance, Guid>>(), empRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateAttendanceDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            Date = new DateTime(2026, 6, 15),
            Status = AttendanceStatus.Present,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task LeaveApply_RejectsForeignCompanyEmployee()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var empId = Guid.NewGuid();

        var foreignEmployee = new Employee(empId, companyB, "EMP-B", "Farah");
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(empId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignEmployee);

        var service = new LeaveAppService(
            Substitute.For<IRepository<LeaveApplication, Guid>>(),
            Substitute.For<IRepository<LeaveType, Guid>>(),
            Substitute.For<IRepository<LeaveAllocation, Guid>>(),
            empRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.ApplyAsync(new CreateLeaveApplicationDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            LeaveTypeId = Guid.NewGuid(),
            FromDate = new DateTime(2026, 7, 1),
            ToDate = new DateTime(2026, 7, 3),
            TotalLeaveDays = 3m,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task LeaveAllocationCreateAndBulk_RejectsInvalidDateRangeAndForeignEmployee()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var empId = Guid.NewGuid();

        var foreignEmployee = new Employee(empId, companyB, "EMP-B", "Kumar");
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(empId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignEmployee);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Employee, Guid>>().Returns(empRepo);

        var service = new LeaveAllocationAppService(
            Substitute.For<IRepository<LeaveAllocation, Guid>>(),
            Substitute.For<IRepository<LeaveType, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exDate = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLeaveAllocationDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            LeaveTypeId = Guid.NewGuid(),
            FromDate = new DateTime(2026, 12, 31),
            ToDate = new DateTime(2026, 1, 1),
            TotalLeavesAllocated = 14m,
        }));
        exDate.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        var exCompany = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLeaveAllocationDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            LeaveTypeId = Guid.NewGuid(),
            FromDate = new DateTime(2026, 1, 1),
            ToDate = new DateTime(2026, 12, 31),
            TotalLeavesAllocated = 14m,
        }));
        exCompany.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exBulkDate = await Should.ThrowAsync<BusinessException>(() => service.BulkAllocateAsync(new BulkLeaveAllocationDto
        {
            CompanyId = companyA,
            LeaveTypeId = Guid.NewGuid(),
            FromDate = new DateTime(2026, 12, 31),
            ToDate = new DateTime(2026, 1, 1),
            TotalLeavesPerEmployee = 14m,
        }));
        exBulkDate.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);
    }

    [Fact]
    public async Task LoanCreate_RejectsForeignCompanyEmployee()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var empId = Guid.NewGuid();

        var foreignEmployee = new Employee(empId, companyB, "EMP-B", "Mei");
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(empId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignEmployee);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Employee, Guid>>().Returns(empRepo);

        var service = new LoanAppService(
            Substitute.For<IRepository<Loan, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLoanDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            LoanType = 0,
            InterestMethod = 0,
            LoanAmount = 5000m,
            AnnualInterestRate = 5m,
            TenureMonths = 12,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task ShiftAssignmentCreate_RejectsInvalidDateRangeAndForeignEmployee()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var empId = Guid.NewGuid();

        var foreignEmployee = new Employee(empId, companyB, "EMP-B", "Zain");
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(empId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignEmployee);

        var service = new ShiftAssignmentAppService(
            Substitute.For<IRepository<ShiftAssignment, Guid>>(),
            empRepo,
            Substitute.For<IRepository<ShiftType, Guid>>());

        var exDate = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateShiftAssignmentDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            ShiftTypeId = Guid.NewGuid(),
            StartDate = new DateTime(2026, 7, 10),
            EndDate = new DateTime(2026, 7, 1),
        }));
        exDate.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        var exCompany = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateShiftAssignmentDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            ShiftTypeId = Guid.NewGuid(),
            StartDate = new DateTime(2026, 7, 1),
            EndDate = new DateTime(2026, 7, 31),
        }));
        exCompany.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
