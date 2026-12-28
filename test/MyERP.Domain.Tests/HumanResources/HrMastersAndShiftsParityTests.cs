using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests.HumanResources;

public class HrMastersAndShiftsParityTests
{
    [Fact]
    public void Designation_Rename_TrimsWhitespace()
    {
        var desig = new Designation(Guid.NewGuid(), "  Software Engineer  ");
        desig.Name.ShouldBe("Software Engineer");

        desig.Rename("  Staff Engineer  ");
        desig.Name.ShouldBe("Staff Engineer");
    }

    [Fact]
    public async Task LeaveTypeAppService_EnforcesUniqueName_AndZeroesDisabledCarryForward()
    {
        var existing = new List<LeaveType>();
        var repo = Substitute.For<IRepository<LeaveType, Guid>>();
        repo.GetQueryableAsync().Returns(_ => Task.FromResult(existing.AsQueryable()));
        repo.InsertAsync(Arg.Any<LeaveType>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var entity = ci.Arg<LeaveType>();
                existing.Add(entity);
                return Task.FromResult(entity);
            });

        var svc = new LeaveTypeAppService(repo);

        // Blank name rejected
        await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateUpdateLeaveTypeDto
        {
            Name = "   ",
            MaxDaysAllowed = 14,
        }));

        // Negative carry forward rejected
        var negEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateUpdateLeaveTypeDto
        {
            Name = "Annual Leave",
            MaxDaysAllowed = 14,
            AllowCarryForward = true,
            MaxCarryForwardDays = -2,
        }));
        negEx.Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        // AllowCarryForward=false resets carry-forward fields to 0
        var created = await svc.CreateAsync(new CreateUpdateLeaveTypeDto
        {
            Name = "  Annual Leave  ",
            MaxDaysAllowed = 14,
            AllowCarryForward = false,
            MaxCarryForwardDays = 5,
            CarryForwardExpiryMonths = 6,
        });
        created.Name.ShouldBe("Annual Leave");
        created.MaxCarryForwardDays.ShouldBe(0);
        created.CarryForwardExpiryMonths.ShouldBe(0);

        // Case-insensitive duplicate rejected
        var dupEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateUpdateLeaveTypeDto
        {
            Name = "annual leave",
            MaxDaysAllowed = 10,
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
    }

    [Fact]
    public async Task ShiftTypeAppService_AllowsOvernightShift_RejectsZeroDurationAndDuplicate()
    {
        var companyId = Guid.NewGuid();
        var existing = new List<ShiftType>();
        var repo = Substitute.For<IRepository<ShiftType, Guid>>();
        repo.GetQueryableAsync().Returns(_ => Task.FromResult(existing.AsQueryable()));
        repo.InsertAsync(Arg.Any<ShiftType>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var entity = ci.Arg<ShiftType>();
                existing.Add(entity);
                return Task.FromResult(entity);
            });

        var svc = new ShiftTypeAppService(repo);

        // Overnight shift 22:00 -> 06:00 must succeed (ERPNext parity)
        var night = await svc.CreateAsync(new CreateShiftTypeDto
        {
            CompanyId = companyId,
            Name = "  Night Shift  ",
            StartTime = new TimeSpan(22, 0, 0),
            EndTime = new TimeSpan(6, 0, 0),
        });
        night.Name.ShouldBe("Night Shift");
        night.StartTime.ShouldBe(new TimeSpan(22, 0, 0));
        night.EndTime.ShouldBe(new TimeSpan(6, 0, 0));

        // Zero-duration shift rejected
        var zeroEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateShiftTypeDto
        {
            CompanyId = companyId,
            Name = "Zero Shift",
            StartTime = new TimeSpan(9, 0, 0),
            EndTime = new TimeSpan(9, 0, 0),
        }));
        zeroEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        // Duplicate name in same company rejected
        var dupEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateShiftTypeDto
        {
            CompanyId = companyId,
            Name = "night shift",
            StartTime = new TimeSpan(21, 0, 0),
            EndTime = new TimeSpan(5, 0, 0),
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
    }

    [Fact]
    public async Task ShiftAssignmentAppService_RejectsForeignShiftType_AndOverlappingActiveShift()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var empId = Guid.NewGuid();
        var shiftAId = Guid.NewGuid();
        var shiftBId = Guid.NewGuid();

        var emp = new Employee(empId, companyA, "EMP-1", "Ali");
        var shiftA = new ShiftType(shiftAId, companyA, "Day Shift", new TimeSpan(9, 0, 0), new TimeSpan(18, 0, 0));
        var shiftB = new ShiftType(shiftBId, companyB, "Foreign Shift", new TimeSpan(9, 0, 0), new TimeSpan(18, 0, 0));

        var assignments = new List<ShiftAssignment>
        {
            new(Guid.NewGuid(), companyA, empId, shiftAId, new DateTime(2026, 8, 1))
            {
                EndDate = new DateTime(2026, 8, 15),
                Status = ShiftAssignmentStatus.Active,
            },
        };

        var saRepo = Substitute.For<IRepository<ShiftAssignment, Guid>>();
        saRepo.GetQueryableAsync().Returns(_ => Task.FromResult(assignments.AsQueryable()));

        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(empId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(emp);
        empRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { emp }.AsQueryable()));

        var stRepo = Substitute.For<IRepository<ShiftType, Guid>>();
        stRepo.FindAsync(shiftAId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(shiftA);
        stRepo.FindAsync(shiftBId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(shiftB);
        stRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { shiftA, shiftB }.AsQueryable()));

        var svc = new ShiftAssignmentAppService(saRepo, empRepo, stRepo);

        // Cross-company shift type rejected
        var companyEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateShiftAssignmentDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            ShiftTypeId = shiftBId,
            StartDate = new DateTime(2026, 9, 1),
            EndDate = new DateTime(2026, 9, 30),
        }));
        companyEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // Overlapping active shift assignment rejected
        var overlapEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateShiftAssignmentDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            ShiftTypeId = shiftAId,
            StartDate = new DateTime(2026, 8, 10),
            EndDate = new DateTime(2026, 8, 25),
        }));
        overlapEx.Code.ShouldBe(MyERPDomainErrorCodes.WorkingHoursOverlap);

        // Batch-loaded GetListAsync populates EmployeeName and ShiftTypeName without per-row FindAsync
        var list = await svc.GetListAsync(new GetShiftAssignmentListDto { CompanyId = companyA, MaxResultCount = 10 });
        list.TotalCount.ShouldBe(1);
        list.Items[0].EmployeeName.ShouldBe("Ali");
        list.Items[0].ShiftTypeName.ShouldBe("Day Shift");
    }

    [Fact]
    public async Task DesignationAppService_RejectsDuplicateCaseInsensitiveName()
    {
        var existing = new List<Designation> { new(Guid.NewGuid(), "Manager") };
        var repo = Substitute.For<IRepository<Designation, Guid>>();
        repo.GetQueryableAsync().Returns(_ => Task.FromResult(existing.AsQueryable()));

        var svc = new DesignationAppService(repo);
        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateUpdateDesignationDto
        {
            Name = "  manager ",
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
    }

    [Fact]
    public async Task EmployeeGroupAppService_RejectsDuplicateNameAndForeignEmployee()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var foreignEmpId = Guid.NewGuid();

        var existingGroups = new List<EmployeeGroup>
        {
            new(Guid.NewGuid(), companyA, "Ops Team"),
        };
        var groupRepo = Substitute.For<IRepository<EmployeeGroup, Guid>>();
        groupRepo.GetQueryableAsync().Returns(_ => Task.FromResult(existingGroups.AsQueryable()));

        var foreignEmp = new Employee(foreignEmpId, companyB, "EMP-B", "Budi");
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { foreignEmp }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Employee, Guid>>().Returns(empRepo);

        var svc = new EmployeeGroupAppService(groupRepo)
        {
            LazyServiceProvider = lazy,
        };

        var dupEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateUpdateEmployeeGroupDto
        {
            CompanyId = companyA,
            GroupName = "  ops team  ",
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateUpdateEmployeeGroupDto
        {
            CompanyId = companyA,
            GroupName = "QA Team",
            Items = [new CreateUpdateEmployeeGroupItemDto { EmployeeId = foreignEmpId, EmployeeName = "Budi" }],
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
