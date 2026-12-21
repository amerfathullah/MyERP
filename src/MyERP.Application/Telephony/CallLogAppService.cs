using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Permissions;
using MyERP.Telephony.Entities;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Telephony;

[Authorize(MyERPPermissions.CallLogs.Default)]
public class CallLogAppService : MyERPAppService, ICallLogAppService
{
    private readonly IRepository<CallLog, Guid> _repository;
    private readonly IRepository<TelephonyCallType, Guid>? _callTypeRepository;

    public CallLogAppService(
        IRepository<CallLog, Guid> repository,
        IRepository<TelephonyCallType, Guid>? callTypeRepository = null)
    {
        _repository = repository;
        _callTypeRepository = callTypeRepository;
    }

    private async Task ValidateCallTypeAsync(Guid? callTypeId)
    {
        if (!callTypeId.HasValue) return;

        var callTypeRepo = _callTypeRepository ?? LazyServiceProvider.LazyGetService<IRepository<TelephonyCallType, Guid>>();
        if (callTypeRepo != null)
        {
            var callType = await callTypeRepo.FindAsync(callTypeId.Value);
            if (callType == null || !callType.IsActive)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Call Type '{callType?.CallTypeName ?? callTypeId.ToString()}' is inactive or not found.");
            }
        }
    }

    public async Task<CallLogDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var hasUnrestrictedAccess = await HasUnrestrictedCallLogAccessAsync();
        if (!CanAccessCallLog(entity, CurrentUser.Id, hasUnrestrictedAccess, hasEmployeeUserPermission: false))
        {
            throw new Volo.Abp.Authorization.AbpAuthorizationException(
                "You are only permitted to view your own call logs.");
        }

        return new CallLogMapper().Map(entity);
    }

    public async Task<PagedResultDto<CallLogDto>> GetListAsync(GetCallLogListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var hasUnrestrictedAccess = await HasUnrestrictedCallLogAccessAsync();
        query = ApplyCallLogPermissionScope(query, CurrentUser.Id, hasUnrestrictedAccess, hasEmployeeUserPermission: false);

        if (input.CallDirection.HasValue)
        {
            query = query.Where(x => x.CallDirection == input.CallDirection.Value);
        }

        if (input.Status.HasValue)
        {
            query = query.Where(x => x.Status == input.Status.Value);
        }

        if (input.TelephonyCallTypeId.HasValue)
        {
            query = query.Where(x => x.TelephonyCallTypeId == input.TelephonyCallTypeId.Value);
        }

        if (input.CustomerId.HasValue)
        {
            query = query.Where(x => x.CustomerId == input.CustomerId.Value);
        }

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter.Trim().ToLower();
            query = query.Where(x => x.CallId.ToLower().Contains(filter) ||
                                     x.From.ToLower().Contains(filter) ||
                                     x.To.ToLower().Contains(filter));
        }

        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(x => x.StartTime ?? x.CreationTime)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount));

        var dtos = entities.Select(new CallLogMapper().Map).ToList();
        return new PagedResultDto<CallLogDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.CallLogs.Create)]
    public async Task<CallLogDto> CreateAsync(CreateCallLogDto input)
    {
        await ValidateCallTypeAsync(input.TelephonyCallTypeId);

        var entity = new CallLog(
            GuidGenerator.Create(),
            input.CallId.Trim(),
            input.From.Trim(),
            input.To.Trim(),
            input.CallDirection,
            input.Status,
            input.StartTime,
            input.Medium?.Trim(),
            input.CustomerId,
            input.EmployeeUserId,
            input.CallReceivedByEmployeeId,
            input.TelephonyCallTypeId,
            CurrentTenant.Id);

        entity.SetSummary(input.Summary);

        await _repository.InsertAsync(entity);
        return new CallLogMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.CallLogs.Edit)]
    public async Task<CallLogDto> UpdateAsync(Guid id, UpdateCallLogDto input)
    {
        var entity = await _repository.GetAsync(id);

        if (input.TelephonyCallTypeId.HasValue && input.TelephonyCallTypeId != entity.TelephonyCallTypeId)
        {
            await ValidateCallTypeAsync(input.TelephonyCallTypeId);
        }

        entity.Status = input.Status;
        entity.Duration = input.Duration;
        entity.EndTime = input.EndTime;
        entity.RecordingUrl = input.RecordingUrl;
        entity.CustomerId = input.CustomerId;
        entity.EmployeeUserId = input.EmployeeUserId;
        entity.CallReceivedByEmployeeId = input.CallReceivedByEmployeeId;
        entity.TelephonyCallTypeId = input.TelephonyCallTypeId;
        entity.SetSummary(input.Summary);

        await _repository.UpdateAsync(entity);
        return new CallLogMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.CallLogs.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }

    public async Task<CallLogDto> StartCallAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.StartCall();
        await _repository.UpdateAsync(entity);
        return new CallLogMapper().Map(entity);
    }

    public async Task<CallLogDto> CompleteCallAsync(Guid id, int durationSeconds, string? recordingUrl = null)
    {
        var entity = await _repository.GetAsync(id);
        entity.CompleteCall(durationSeconds, recordingUrl);
        await _repository.UpdateAsync(entity);
        return new CallLogMapper().Map(entity);
    }

    public async Task<CallLogDto> FailCallAsync(Guid id, CallStatus failureStatus)
    {
        var entity = await _repository.GetAsync(id);
        entity.FailCall(failureStatus);
        await _repository.UpdateAsync(entity);
        return new CallLogMapper().Map(entity);
    }

    private async Task<bool> HasUnrestrictedCallLogAccessAsync()
    {
        if (!CurrentUser.IsAuthenticated || !CurrentUser.Id.HasValue)
        {
            return true;
        }

        if (CurrentUser.IsInRole("admin"))
        {
            return true;
        }

        return await AuthorizationService.IsGrantedAsync(MyERPPermissions.CallLogs.Edit)
            || await AuthorizationService.IsGrantedAsync(MyERPPermissions.CallLogs.Delete);
    }

    /// <summary>
    /// Determines whether a user may access a specific Call Log per ERPNext PR #72116
    /// (<c>call_log.py: has_permission</c>):
    /// - Unrestricted users (e.g. System Manager / CallLog managers) and the call's own employee user always have access.
    /// - Employees without Employee user permissions see ONLY their own calls, never other employees' received calls.
    /// - Employees WITH Employee user permissions may also see received calls (<c>CallReceivedByEmployeeId != null</c>).
    /// </summary>
    public static bool CanAccessCallLog(
        CallLog callLog,
        Guid? currentUserId,
        bool hasUnrestrictedAccess,
        bool hasEmployeeUserPermission)
    {
        if (hasUnrestrictedAccess)
        {
            return true;
        }

        if (currentUserId.HasValue && callLog.EmployeeUserId.HasValue && callLog.EmployeeUserId.Value == currentUserId.Value)
        {
            return true;
        }

        return callLog.CallReceivedByEmployeeId.HasValue && hasEmployeeUserPermission;
    }

    /// <summary>
    /// Applies Call Log visibility scoping per ERPNext PR #72116 (<c>call_log.py: get_permission_query_conditions</c>).
    /// </summary>
    public static IQueryable<CallLog> ApplyCallLogPermissionScope(
        IQueryable<CallLog> query,
        Guid? currentUserId,
        bool hasUnrestrictedAccess,
        bool hasEmployeeUserPermission)
    {
        if (hasUnrestrictedAccess)
        {
            return query;
        }

        if (!hasEmployeeUserPermission)
        {
            return currentUserId.HasValue
                ? query.Where(x => x.EmployeeUserId == currentUserId.Value)
                : query.Where(_ => false);
        }

        return currentUserId.HasValue
            ? query.Where(x => x.CallReceivedByEmployeeId != null || x.EmployeeUserId == currentUserId.Value)
            : query.Where(x => x.CallReceivedByEmployeeId != null);
    }
}
