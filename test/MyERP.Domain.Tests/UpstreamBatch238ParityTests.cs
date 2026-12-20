using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.DomainServices;
using MyERP.CRM.Entities;
using MyERP.HumanResources;
using MyERP.HumanResources.DomainServices;
using MyERP.HumanResources.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch238ParityTests
{
    [Fact]
    public async Task AutoRepeat_And_AutoRepeatService_FireOnTimestampedEndDate()
    {
        var companyId = Guid.NewGuid();
        var repeat = new AutoRepeat(
            Guid.NewGuid(),
            companyId,
            "SalesInvoice",
            Guid.NewGuid(),
            RepeatFrequency.Monthly,
            startDate: new DateTime(2026, 1, 31),
            endDate: new DateTime(2026, 6, 30))
        {
            NextScheduleDate = new DateTime(2026, 6, 30, 8, 0, 0),
            IsEnabled = true,
        };

        // Final run on EndDate with timestamped asOfDate (e.g. DateTime.UtcNow) must be due
        repeat.IsDueOn(new DateTime(2026, 6, 30, 14, 30, 0)).ShouldBeTrue();
        repeat.IsDueOn(new DateTime(2026, 7, 1, 0, 0, 0)).ShouldBeFalse();

        var repo = Substitute.For<IRepository<AutoRepeat, Guid>>();
        repo.GetQueryableAsync().Returns(Task.FromResult(new[] { repeat }.AsQueryable()));
        var service = new AutoRepeatService(repo);

        var due = await service.GetDueAutoRepeatsAsync(new DateTime(2026, 6, 30, 14, 30, 0), companyId);
        due.Count.ShouldBe(1);
        due[0].Id.ShouldBe(repeat.Id);
    }

    [Fact]
    public async Task LeaveManager_And_UnpaidLeaveProration_CountWholeDaysOnTimestampedPeriodEnd()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var leaveTypeId = Guid.NewGuid();

        var unpaidType = new LeaveType(leaveTypeId, "Unpaid Leave", 365m)
        {
            IsPaidLeave = false,
            IsActive = true,
        };

        // Leave starting with timestamp on last day of June pay period (June 30 09:00)
        var leave = new LeaveApplication(
            Guid.NewGuid(), companyId, employeeId, leaveTypeId,
            fromDate: new DateTime(2026, 6, 30, 9, 0, 0),
            toDate: new DateTime(2026, 6, 30, 17, 0, 0),
            totalLeaveDays: 1m);
        leave.Approve();

        var leaveRepo = Substitute.For<IRepository<LeaveApplication, Guid>>();
        leaveRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { leave }.AsQueryable()));

        var typeRepo = Substitute.For<IRepository<LeaveType, Guid>>();
        typeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { unpaidType }.AsQueryable()));

        var manager = new LeaveManager(
            leaveRepo,
            Substitute.For<IRepository<LeaveAllocation, Guid>>(),
            typeRepo);

        var daysFromManager = await manager.GetUnpaidLeaveDaysAsync(
            employeeId, new DateTime(2026, 6, 1), new DateTime(2026, 6, 30));
        daysFromManager.ShouldBe(1m);

        var proration = new UnpaidLeaveProrationService(leaveRepo, typeRepo);
        var daysFromProration = await proration.GetUnpaidLeaveDaysAsync(
            employeeId, new DateTime(2026, 6, 1), new DateTime(2026, 6, 30));
        daysFromProration.ShouldBe(1m);
    }

    [Fact]
    public async Task ContractRenewalService_ProcessRenewalsAsync_ProcessesTimestampedEndDateOnAsOfDay()
    {
        var companyId = Guid.NewGuid();
        var contract = new Contract(
            Guid.NewGuid(),
            companyId,
            "CON-001",
            "Customer",
            Guid.NewGuid(),
            startDate: new DateTime(2025, 7, 1))
        {
            EndDate = new DateTime(2026, 6, 30, 18, 0, 0),
            IsAutoRenewal = true,
        };
        contract.Sign(new DateTime(2025, 7, 1));

        var repo = Substitute.For<IRepository<Contract, Guid>>();
        repo.GetListAsync(Arg.Any<Expression<Func<Contract, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<Contract, bool>>>().Compile();
                return Task.FromResult(new[] { contract }.Where(pred).ToList());
            });
        repo.UpdateAsync(Arg.Any<Contract>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Contract>()));

        var service = new ContractRenewalService(repo);
        await service.ProcessRenewalsAsync(new DateTime(2026, 6, 30));

        // Contract ending June 30 18:00 must be renewed when nightly job runs for June 30 00:00
        contract.EndDate!.Value.Year.ShouldBe(2027);
    }
}
