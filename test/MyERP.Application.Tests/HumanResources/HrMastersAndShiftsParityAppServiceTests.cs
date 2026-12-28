using System;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.HumanResources;

public abstract class HrMastersAndShiftsParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task ShiftTypeAndAssignment_EnforceOvernightValidity_CompanyGuard_AndNoOverlap()
    {
        Guid companyAId = default;
        Guid companyBId = default;
        Guid empAId = default;

        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var empRepo = GetRequiredService<IRepository<Employee, Guid>>();
            var compA = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "HR Shift Co A"), autoSave: true);
            var compB = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "HR Shift Co B"), autoSave: true);
            var empA = await empRepo.InsertAsync(new Employee(Guid.NewGuid(), compA.Id, "EMP-SH-1", "Aina"), autoSave: true);
            companyAId = compA.Id;
            companyBId = compB.Id;
            empAId = empA.Id;
        });

        var shiftTypeSvc = GetRequiredService<IShiftTypeAppService>();
        var assignmentSvc = GetRequiredService<IShiftAssignmentAppService>();

        // Overnight shift succeeds
        var nightShift = await shiftTypeSvc.CreateAsync(new CreateShiftTypeDto
        {
            CompanyId = companyAId,
            Name = "Night Shift",
            StartTime = new TimeSpan(22, 0, 0),
            EndTime = new TimeSpan(6, 0, 0),
        });
        nightShift.Name.ShouldBe("Night Shift");

        var foreignShift = await shiftTypeSvc.CreateAsync(new CreateShiftTypeDto
        {
            CompanyId = companyBId,
            Name = "Night Shift",
            StartTime = new TimeSpan(22, 0, 0),
            EndTime = new TimeSpan(6, 0, 0),
        });

        // Duplicate name in same company fails
        var dupShiftEx = await Should.ThrowAsync<BusinessException>(() => shiftTypeSvc.CreateAsync(new CreateShiftTypeDto
        {
            CompanyId = companyAId,
            Name = "night shift",
            StartTime = new TimeSpan(21, 0, 0),
            EndTime = new TimeSpan(5, 0, 0),
        }));
        dupShiftEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        // Foreign company shift type rejected on assignment
        var foreignEx = await Should.ThrowAsync<BusinessException>(() => assignmentSvc.CreateAsync(new CreateShiftAssignmentDto
        {
            CompanyId = companyAId,
            EmployeeId = empAId,
            ShiftTypeId = foreignShift.Id,
            StartDate = new DateTime(2026, 10, 1),
            EndDate = new DateTime(2026, 10, 15),
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // Valid assignment succeeds and GetListAsync populates names
        var first = await assignmentSvc.CreateAsync(new CreateShiftAssignmentDto
        {
            CompanyId = companyAId,
            EmployeeId = empAId,
            ShiftTypeId = nightShift.Id,
            StartDate = new DateTime(2026, 10, 1),
            EndDate = new DateTime(2026, 10, 15),
        });
        first.EmployeeName.ShouldBe("Aina");
        first.ShiftTypeName.ShouldBe("Night Shift");

        var list = await assignmentSvc.GetListAsync(new GetShiftAssignmentListDto { CompanyId = companyAId, MaxResultCount = 10 });
        list.Items.ShouldContain(x => x.Id == first.Id && x.EmployeeName == "Aina" && x.ShiftTypeName == "Night Shift");

        // Overlapping active assignment rejected
        var overlapEx = await Should.ThrowAsync<BusinessException>(() => assignmentSvc.CreateAsync(new CreateShiftAssignmentDto
        {
            CompanyId = companyAId,
            EmployeeId = empAId,
            ShiftTypeId = nightShift.Id,
            StartDate = new DateTime(2026, 10, 10),
            EndDate = new DateTime(2026, 10, 20),
        }));
        overlapEx.Code.ShouldBe(MyERPDomainErrorCodes.WorkingHoursOverlap);
    }

    [Fact]
    public async Task LeaveType_Designation_EmployeeGroup_EnforceUniqueness()
    {
        Guid companyId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "HR Master Co"), autoSave: true);
            companyId = company.Id;
        });

        var leaveTypeSvc = GetRequiredService<ILeaveTypeAppService>();
        var desigSvc = GetRequiredService<IDesignationAppService>();
        var groupSvc = GetRequiredService<IEmployeeGroupAppService>();

        var lt = await leaveTypeSvc.CreateAsync(new CreateUpdateLeaveTypeDto
        {
            Name = "Parity Study Leave",
            MaxDaysAllowed = 5,
            AllowCarryForward = false,
            MaxCarryForwardDays = 3,
        });
        lt.MaxCarryForwardDays.ShouldBe(0);

        var ltDup = await Should.ThrowAsync<BusinessException>(() => leaveTypeSvc.CreateAsync(new CreateUpdateLeaveTypeDto
        {
            Name = "parity study leave",
            MaxDaysAllowed = 5,
        }));
        ltDup.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        await desigSvc.CreateAsync(new CreateUpdateDesignationDto { Name = "Lead Architect" });
        var desigDup = await Should.ThrowAsync<BusinessException>(() => desigSvc.CreateAsync(new CreateUpdateDesignationDto
        {
            Name = "lead architect",
        }));
        desigDup.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        await groupSvc.CreateAsync(new CreateUpdateEmployeeGroupDto { CompanyId = companyId, GroupName = "Core Eng" });
        var groupDup = await Should.ThrowAsync<BusinessException>(() => groupSvc.CreateAsync(new CreateUpdateEmployeeGroupDto
        {
            CompanyId = companyId,
            GroupName = "core eng",
        }));
        groupDup.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
    }
}
