using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.Employees.Default)]
public class ShiftAssignmentAppService : ApplicationService, IShiftAssignmentAppService
{
    private readonly IRepository<ShiftAssignment, Guid> _repository;
    private readonly IRepository<Employee, Guid> _employeeRepository;
    private readonly IRepository<ShiftType, Guid> _shiftTypeRepository;

    public ShiftAssignmentAppService(
        IRepository<ShiftAssignment, Guid> repository,
        IRepository<Employee, Guid> employeeRepository,
        IRepository<ShiftType, Guid> shiftTypeRepository)
    {
        _repository = repository;
        _employeeRepository = employeeRepository;
        _shiftTypeRepository = shiftTypeRepository;
    }

    private async Task<ShiftAssignmentDto> MapWithNamesAsync(ShiftAssignment assignment)
    {
        var dto = MapBaseDto(assignment);
        var employee = await _employeeRepository.FindAsync(assignment.EmployeeId);
        dto.EmployeeName = employee?.FullName;
        var shiftType = await _shiftTypeRepository.FindAsync(assignment.ShiftTypeId);
        dto.ShiftTypeName = shiftType?.Name;
        return dto;
    }

    private ShiftAssignmentDto MapBaseDto(ShiftAssignment assignment)
        => LazyServiceProvider != null
            ? ObjectMapper.Map<ShiftAssignment, ShiftAssignmentDto>(assignment)
            : new ShiftAssignmentDto
            {
                Id = assignment.Id,
                CompanyId = assignment.CompanyId,
                EmployeeId = assignment.EmployeeId,
                ShiftTypeId = assignment.ShiftTypeId,
                StartDate = assignment.StartDate,
                EndDate = assignment.EndDate,
                Status = assignment.Status,
            };

    public async Task<ShiftAssignmentDto> GetAsync(Guid id) => await MapWithNamesAsync(await _repository.GetAsync(id));

    public async Task<PagedResultDto<ShiftAssignmentDto>> GetListAsync(GetShiftAssignmentListDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(a => a.CompanyId == input.CompanyId.Value);
        if (input.EmployeeId.HasValue)
            query = query.Where(a => a.EmployeeId == input.EmployeeId.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(a => a.StartDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        var employeeIds = items.Select(i => i.EmployeeId).Distinct().ToList();
        var shiftTypeIds = items.Select(i => i.ShiftTypeId).Distinct().ToList();

        var empMap = employeeIds.Count > 0
            ? (await _employeeRepository.GetQueryableAsync())
                .Where(e => employeeIds.Contains(e.Id))
                .ToDictionary(e => e.Id, e => e.FullName)
            : new Dictionary<Guid, string>();

        var shiftMap = shiftTypeIds.Count > 0
            ? (await _shiftTypeRepository.GetQueryableAsync())
                .Where(s => shiftTypeIds.Contains(s.Id))
                .ToDictionary(s => s.Id, s => s.Name)
            : new Dictionary<Guid, string>();

        var dtos = items.Select(item =>
        {
            var dto = MapBaseDto(item);
            if (empMap.TryGetValue(item.EmployeeId, out var empName))
                dto.EmployeeName = empName;
            if (shiftMap.TryGetValue(item.ShiftTypeId, out var shiftName))
                dto.ShiftTypeName = shiftName;
            return dto;
        }).ToList();

        return new PagedResultDto<ShiftAssignmentDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<ShiftAssignmentDto> CreateAsync(CreateShiftAssignmentDto input)
    {
        ValidateDates(input.StartDate, input.EndDate);
        await ValidateEmployeeCompanyAsync(input.CompanyId, input.EmployeeId);
        await ValidateShiftTypeCompanyAsync(input.CompanyId, input.ShiftTypeId);
        await ValidateNoOverlappingActiveShiftAsync(input.EmployeeId, input.StartDate.Date, input.EndDate?.Date, excludeId: null);

        var id = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var tenantId = LazyServiceProvider != null ? CurrentTenant.Id : null;
        var assignment = new ShiftAssignment(id, input.CompanyId, input.EmployeeId, input.ShiftTypeId, input.StartDate, tenantId)
        {
            EndDate = input.EndDate?.Date,
        };
        await _repository.InsertAsync(assignment);
        return await MapWithNamesAsync(assignment);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<ShiftAssignmentDto> UpdateAsync(Guid id, CreateShiftAssignmentDto input)
    {
        ValidateDates(input.StartDate, input.EndDate);
        var assignment = await _repository.GetAsync(id);
        await ValidateEmployeeCompanyAsync(assignment.CompanyId, input.EmployeeId);
        await ValidateShiftTypeCompanyAsync(assignment.CompanyId, input.ShiftTypeId);
        if (assignment.Status == ShiftAssignmentStatus.Active)
        {
            await ValidateNoOverlappingActiveShiftAsync(input.EmployeeId, input.StartDate.Date, input.EndDate?.Date, excludeId: id);
        }

        assignment.EmployeeId = input.EmployeeId;
        assignment.ShiftTypeId = input.ShiftTypeId;
        assignment.StartDate = input.StartDate.Date;
        assignment.EndDate = input.EndDate?.Date;
        await _repository.UpdateAsync(assignment);
        return await MapWithNamesAsync(assignment);
    }

    [Authorize(MyERPPermissions.Employees.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);

    private static void ValidateDates(DateTime startDate, DateTime? endDate)
    {
        if (endDate.HasValue && endDate.Value.Date < startDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }
    }

    private async Task ValidateEmployeeCompanyAsync(Guid companyId, Guid employeeId)
    {
        if (companyId == Guid.Empty || employeeId == Guid.Empty)
            return;

        var employee = await _employeeRepository.FindAsync(employeeId);
        if (employee != null && employee.CompanyId != Guid.Empty && employee.CompanyId != companyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("employeeCompany", employee.CompanyId)
                .WithData("documentCompany", companyId);
        }
    }

    private async Task ValidateShiftTypeCompanyAsync(Guid companyId, Guid shiftTypeId)
    {
        if (companyId == Guid.Empty || shiftTypeId == Guid.Empty)
            return;

        var shiftType = await _shiftTypeRepository.FindAsync(shiftTypeId);
        if (shiftType != null && shiftType.CompanyId != Guid.Empty && shiftType.CompanyId != companyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("shiftTypeCompany", shiftType.CompanyId)
                .WithData("documentCompany", companyId);
        }
    }

    /// <summary>
    /// Per ERPNext shift_assignment.py (validate_overlapping_shifts):
    /// rejects overlapping Active shift assignments for the same employee.
    /// </summary>
    private async Task ValidateNoOverlappingActiveShiftAsync(
        Guid employeeId,
        DateTime startDate,
        DateTime? endDate,
        Guid? excludeId)
    {
        var query = await _repository.GetQueryableAsync();
        var activeForEmployee = query
            .Where(a => a.EmployeeId == employeeId
                && a.Status == ShiftAssignmentStatus.Active
                && (!excludeId.HasValue || a.Id != excludeId.Value))
            .ToList();

        var newEnd = endDate ?? DateTime.MaxValue;
        foreach (var existing in activeForEmployee)
        {
            var existingStart = existing.StartDate.Date;
            var existingEnd = existing.EndDate?.Date ?? DateTime.MaxValue;
            if (startDate <= existingEnd && existingStart <= newEnd)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.WorkingHoursOverlap)
                    .WithData("employeeId", employeeId)
                    .WithData("existingAssignmentId", existing.Id)
                    .WithData("detail", "Employee already has an overlapping active shift assignment for this date range.");
            }
        }
    }
}
