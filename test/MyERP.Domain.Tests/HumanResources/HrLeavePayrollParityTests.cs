using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.HumanResources.DomainServices;
using MyERP.HumanResources.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.HumanResources;

public class HrLeavePayrollParityTests
{
    [Fact]
    public async Task LeaveManager_DeductOnApproval_SkipsAllocationForUnpaidLeave_AndAllowsNegativeWhenConfigured()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var lwpTypeId = Guid.NewGuid();
        var negTypeId = Guid.NewGuid();
        var strictTypeId = Guid.NewGuid();

        var lwpType = new LeaveType(lwpTypeId, "Unpaid Leave", 365m) { IsPaidLeave = false, AllowNegativeBalance = false };
        var negType = new LeaveType(negTypeId, "Advance Leave", 10m) { IsPaidLeave = true, AllowNegativeBalance = true };
        var strictType = new LeaveType(strictTypeId, "Annual Leave", 14m) { IsPaidLeave = true, AllowNegativeBalance = false };

        var negAllocation = new LeaveAllocation(Guid.NewGuid(), companyId, employeeId, negTypeId,
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), 2m);
        var strictAllocation = new LeaveAllocation(Guid.NewGuid(), companyId, employeeId, strictTypeId,
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), 2m);

        var allocations = new List<LeaveAllocation> { negAllocation, strictAllocation };

        var leaveRepo = Substitute.For<IRepository<LeaveApplication, Guid>>();
        var allocRepo = Substitute.For<IRepository<LeaveAllocation, Guid>>();
        allocRepo.GetQueryableAsync().Returns(_ => Task.FromResult(allocations.AsQueryable()));
        var typeRepo = Substitute.For<IRepository<LeaveType, Guid>>();
        typeRepo.FindAsync(lwpTypeId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(lwpType);
        typeRepo.FindAsync(negTypeId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(negType);
        typeRepo.FindAsync(strictTypeId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(strictType);

        var manager = new LeaveManager(leaveRepo, allocRepo, typeRepo);

        // 1) Unpaid leave (LWP) with NO allocation succeeds without throwing or deducting
        var lwpApp = new LeaveApplication(Guid.NewGuid(), companyId, employeeId, lwpTypeId,
            new DateTime(2026, 6, 10), new DateTime(2026, 6, 10), 1m);
        await manager.DeductOnApprovalAsync(lwpApp);

        // 2) AllowNegativeBalance allows deducting beyond remaining balance (2 -> -3)
        var negApp = new LeaveApplication(Guid.NewGuid(), companyId, employeeId, negTypeId,
            new DateTime(2026, 6, 1), new DateTime(2026, 6, 5), 5m);
        await manager.DeductOnApprovalAsync(negApp);
        negAllocation.Balance.ShouldBe(-3m);

        // 3) Paid leave without AllowNegativeBalance still rejects insufficient balance
        var strictApp = new LeaveApplication(Guid.NewGuid(), companyId, employeeId, strictTypeId,
            new DateTime(2026, 6, 1), new DateTime(2026, 6, 5), 5m);
        var ex = await Should.ThrowAsync<BusinessException>(() => manager.DeductOnApprovalAsync(strictApp));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InsufficientLeaveBalance);
    }

    [Fact]
    public async Task UnpaidLeaveDays_HonorsHalfDayLeaveAndCrossMonthClipping()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var lwpTypeId = Guid.NewGuid();

        var lwpType = new LeaveType(lwpTypeId, "Unpaid Leave", 365m) { IsPaidLeave = false, IsActive = true };

        var halfDayLeave = new LeaveApplication(Guid.NewGuid(), companyId, employeeId, lwpTypeId,
            new DateTime(2026, 2, 10), new DateTime(2026, 2, 10), 0.5m)
        {
            HalfDay = true,
        };
        halfDayLeave.Approve();

        var crossMonthHalfDay = new LeaveApplication(Guid.NewGuid(), companyId, employeeId, lwpTypeId,
            new DateTime(2026, 1, 30), new DateTime(2026, 2, 2), 3.5m)
        {
            HalfDay = true,
        };
        crossMonthHalfDay.Approve();

        var leaves = new List<LeaveApplication> { halfDayLeave, crossMonthHalfDay };
        var leaveRepo = Substitute.For<IRepository<LeaveApplication, Guid>>();
        leaveRepo.GetQueryableAsync().Returns(_ => Task.FromResult(leaves.AsQueryable()));

        var typeRepo = Substitute.For<IRepository<LeaveType, Guid>>();
        typeRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { lwpType }.AsQueryable()));

        var prorationSvc = new UnpaidLeaveProrationService(leaveRepo, typeRepo);
        var leaveManager = new LeaveManager(leaveRepo, Substitute.For<IRepository<LeaveAllocation, Guid>>(), typeRepo);

        // Jan: Jan 30..31 = 2.0 full days
        var janDays = await prorationSvc.GetUnpaidLeaveDaysAsync(employeeId, new DateTime(2026, 1, 1), new DateTime(2026, 1, 31));
        janDays.ShouldBe(2.0m);
        (await leaveManager.GetUnpaidLeaveDaysAsync(employeeId, new DateTime(2026, 1, 1), new DateTime(2026, 1, 31))).ShouldBe(2.0m);

        // Feb: Feb 1..2 with half day (1.5) + Feb 10 half day (0.5) = 2.0 days
        var febDays = await prorationSvc.GetUnpaidLeaveDaysAsync(employeeId, new DateTime(2026, 2, 1), new DateTime(2026, 2, 28));
        febDays.ShouldBe(2.0m);
        (await leaveManager.GetUnpaidLeaveDaysAsync(employeeId, new DateTime(2026, 2, 1), new DateTime(2026, 2, 28))).ShouldBe(2.0m);

        // Feb (28 days) proration with 28 LWP days -> 0 gross (not 2/30!)
        var (febFullLwpGross, _, _) = UnpaidLeaveProrationService.CalculateProration(2800m, 28m, 28);
        febFullLwpGross.ShouldBe(0m);
    }
}
