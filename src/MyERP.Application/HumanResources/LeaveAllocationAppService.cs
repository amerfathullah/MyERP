using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

/// <summary>
/// Manages leave allocations — assigns annual leave balance to employees.
/// HR admins allocate leaves at start of fiscal year; system deducts on approval.
/// </summary>
[Authorize(MyERPPermissions.Employees.Edit)]
public class LeaveAllocationAppService : ApplicationService, ILeaveAllocationAppService
{
    private readonly IRepository<LeaveAllocation, Guid> _repository;
    private readonly IRepository<LeaveType, Guid> _leaveTypeRepository;

    public LeaveAllocationAppService(
        IRepository<LeaveAllocation, Guid> repository,
        IRepository<LeaveType, Guid> leaveTypeRepository)
    {
        _repository = repository;
        _leaveTypeRepository = leaveTypeRepository;
    }

    public async Task<PagedResultDto<LeaveAllocationDto>> GetListAsync(GetLeaveAllocationListDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.EmployeeId.HasValue)
            query = query.Where(a => a.EmployeeId == input.EmployeeId.Value);
        if (input.CompanyId.HasValue)
            query = query.Where(a => a.CompanyId == input.CompanyId.Value);
        if (input.LeaveTypeId.HasValue)
            query = query.Where(a => a.LeaveTypeId == input.LeaveTypeId.Value);

        var totalCount = query.Count();
        var items = query
            .OrderByDescending(a => a.FromDate)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        return new PagedResultDto<LeaveAllocationDto>(
            totalCount,
            items.Select(ObjectMapper.Map<LeaveAllocation, LeaveAllocationDto>).ToList());
    }

    public async Task<LeaveAllocationDto> GetAsync(Guid id)
    {
        var alloc = await _repository.GetAsync(id);
        return ObjectMapper.Map<LeaveAllocation, LeaveAllocationDto>(alloc);
    }

    /// <summary>
    /// Get current balance for an employee's leave type (for UI display).
    /// </summary>
    public async Task<decimal> GetBalanceAsync(Guid employeeId, Guid leaveTypeId, DateTime asOfDate)
    {
        var asOfDay = asOfDate.Date;
        var asOfNextDay = asOfDay == DateTime.MaxValue.Date ? DateTime.MaxValue : asOfDay.AddDays(1);
        var query = await _repository.GetQueryableAsync();
        var allocation = query.FirstOrDefault(a =>
            a.EmployeeId == employeeId
            && a.LeaveTypeId == leaveTypeId
            && a.FromDate < asOfNextDay
            && a.ToDate >= asOfDay);

        return allocation?.Balance ?? 0m;
    }

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<LeaveAllocationDto> CreateAsync(CreateLeaveAllocationDto input)
    {
        if (input.ToDate.Date < input.FromDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        await ValidateEmployeeCompanyAsync(input.CompanyId, input.EmployeeId);

        var alloc = new LeaveAllocation(
            GuidGenerator.Create(),
            input.CompanyId,
            input.EmployeeId,
            input.LeaveTypeId,
            input.FromDate,
            input.ToDate,
            input.TotalLeavesAllocated,
            CurrentTenant.Id)
        {
            CarryForwardDays = input.CarryForwardDays,
        };

        await _repository.InsertAsync(alloc, autoSave: true);
        return ObjectMapper.Map<LeaveAllocation, LeaveAllocationDto>(alloc);
    }

    /// <summary>
    /// Bulk-allocate leaves for all active employees of a company for a leave type.
    /// Common operation at start of fiscal year.
    /// </summary>
    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<int> BulkAllocateAsync(BulkLeaveAllocationDto input)
    {
        if (input.ToDate.Date < input.FromDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        var employeeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>();
        var empQuery = await employeeRepo.GetQueryableAsync();
        var activeEmployees = empQuery
            .Where(e => e.CompanyId == input.CompanyId && e.Status == EmploymentStatus.Active)
            .Select(e => e.Id)
            .ToList();

        var count = 0;
        foreach (var empId in activeEmployees)
        {
            // Check for existing allocation in same period
            var existingQuery = await _repository.GetQueryableAsync();
            var exists = existingQuery.Any(a =>
                a.EmployeeId == empId
                && a.LeaveTypeId == input.LeaveTypeId
                && a.FromDate == input.FromDate
                && a.ToDate == input.ToDate);

            if (exists) continue; // Skip already allocated

            var alloc = new LeaveAllocation(
                GuidGenerator.Create(),
                input.CompanyId,
                empId,
                input.LeaveTypeId,
                input.FromDate,
                input.ToDate,
                input.TotalLeavesPerEmployee,
                CurrentTenant.Id);

            await _repository.InsertAsync(alloc);
            count++;
        }

        return count;
    }

    [Authorize(MyERPPermissions.Employees.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var alloc = await _repository.GetAsync(id);
        if (alloc.LeavesUsed > 0)
        {
            throw new Volo.Abp.BusinessException("MyERP:14002")
                .WithData("used", alloc.LeavesUsed);
        }
        await _repository.DeleteAsync(id);
    }

    private async Task ValidateEmployeeCompanyAsync(Guid companyId, Guid employeeId)
    {
        if (companyId == Guid.Empty || employeeId == Guid.Empty || LazyServiceProvider == null)
            return;

        var empRepo = LazyServiceProvider.LazyGetService<IRepository<Employee, Guid>>();
        if (empRepo == null)
            return;

        var employee = await empRepo.FindAsync(employeeId)
            ?? (await empRepo.GetQueryableAsync())?.FirstOrDefault(e => e.Id == employeeId);
        if (employee != null && employee.CompanyId != Guid.Empty && employee.CompanyId != companyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("employeeCompany", employee.CompanyId)
                .WithData("allocationCompany", companyId);
        }
    }
}
