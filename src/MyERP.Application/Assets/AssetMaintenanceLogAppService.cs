using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Maintenance.Entities;
using MyERP.Maintenance;
using MyERP.Assets.Entities;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Assets;

[Authorize(MyERPPermissions.AssetMaintenanceLogs.Default)]
public class AssetMaintenanceLogAppService :
    CrudAppService<
        AssetMaintenanceLog,
        AssetMaintenanceLogDto,
        Guid,
        GetAssetMaintenanceLogListDto,
        CreateUpdateAssetMaintenanceLogDto>,
    IAssetMaintenanceLogAppService
{
    private readonly IRepository<AssetMaintenance, Guid> _maintenanceRepository;
    private readonly IRepository<Asset, Guid> _assetRepository;

    public AssetMaintenanceLogAppService(
        IRepository<AssetMaintenanceLog, Guid> repository,
        IRepository<AssetMaintenance, Guid> maintenanceRepository,
        IRepository<Asset, Guid> assetRepository)
        : base(repository)
    {
        _maintenanceRepository = maintenanceRepository;
        _assetRepository = assetRepository;
        GetPolicyName = MyERPPermissions.AssetMaintenanceLogs.Default;
        GetListPolicyName = MyERPPermissions.AssetMaintenanceLogs.Default;
        CreatePolicyName = MyERPPermissions.AssetMaintenanceLogs.Create;
        UpdatePolicyName = MyERPPermissions.AssetMaintenanceLogs.Edit;
        DeletePolicyName = MyERPPermissions.AssetMaintenanceLogs.Delete;
    }

    protected override async Task<IQueryable<AssetMaintenanceLog>> CreateFilteredQueryAsync(GetAssetMaintenanceLogListDto input)
    {
        var query = await base.CreateFilteredQueryAsync(input);
        if (input.CompanyId.HasValue)
        {
            query = query.Where(l => l.CompanyId == input.CompanyId.Value);
        }
        if (input.AssetId.HasValue)
        {
            query = query.Where(l => l.AssetId == input.AssetId.Value);
        }
        if (input.AssetMaintenanceId.HasValue)
        {
            query = query.Where(l => l.AssetMaintenanceId == input.AssetMaintenanceId.Value);
        }
        if (input.Status.HasValue)
        {
            query = query.Where(l => l.Status == input.Status.Value);
        }
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            query = query.Where(l => l.MaintenanceTask.Contains(input.Filter) ||
                                     (l.AssetName != null && l.AssetName.Contains(input.Filter)) ||
                                     (l.AssignTo != null && l.AssignTo.Contains(input.Filter)));
        }
        return query;
    }

    [Authorize(MyERPPermissions.AssetMaintenanceLogs.Create)]
    public override async Task<AssetMaintenanceLogDto> CreateAsync(CreateUpdateAssetMaintenanceLogDto input)
    {
        if (input.Cost.HasValue && input.Cost.Value < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(input.Cost));
        }

        // Per ERPNext asset_maintenance_log.py validate_task(): task must belong to the parent Asset Maintenance
        if (input.AssetMaintenanceTaskId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(input.AssetMaintenanceTaskId))
                .WithData("detail", "Please select a Task.");
        }

        var maintenanceQuery = await _maintenanceRepository.WithDetailsAsync(m => m.Tasks);
        var maintenance = await AsyncExecuter.FirstOrDefaultAsync(maintenanceQuery.Where(m => m.Id == input.AssetMaintenanceId));
        if (maintenance == null || !maintenance.Tasks.Any(t => t.Id == input.AssetMaintenanceTaskId))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(input.AssetMaintenanceTaskId))
                .WithData("detail", "Task does not belong to the specified Asset Maintenance.");
        }

        var entity = new AssetMaintenanceLog(
            GuidGenerator.Create(),
            input.CompanyId,
            input.AssetMaintenanceId,
            input.AssetMaintenanceTaskId,
            input.AssetId,
            input.MaintenanceTask,
            input.DueDate,
            input.Periodicity)
        {
            AssetName = input.AssetName,
            ItemId = input.ItemId,
            ItemCode = input.ItemCode,
            ItemName = input.ItemName,
            MaintenanceType = input.MaintenanceType,
            AssignToEmployeeId = input.AssignToEmployeeId,
            AssignTo = input.AssignTo,
            AssignToName = input.AssignToName,
            HasCertificate = input.HasCertificate,
            CertificateDetails = input.CertificateDetails,
            Cost = input.Cost,
            Remarks = input.Remarks,
            Description = input.Description,
            CertificateNo = input.CertificateNo,
        };

        entity.CheckOverdue(MalaysiaTime.Now);
        await Repository.InsertAsync(entity, autoSave: true);
        await LogDocumentActivityAsync(entity, "Created", string.Empty, entity.Status.ToString(), $"Created Asset Maintenance Log for {entity.MaintenanceTask}");
        return ObjectMapper.Map<AssetMaintenanceLog, AssetMaintenanceLogDto>(entity);
    }

    [Authorize(MyERPPermissions.AssetMaintenanceLogs.Edit)]
    public override async Task<AssetMaintenanceLogDto> UpdateAsync(Guid id, CreateUpdateAssetMaintenanceLogDto input)
    {
        if (input.Cost.HasValue && input.Cost.Value < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(input.Cost));
        }

        var entity = await Repository.GetAsync(id);
        if (entity.Status == AssetMaintenanceStatus.Completed || entity.Status == AssetMaintenanceStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "AssetMaintenanceLog")
                .WithData("status", entity.Status.ToString());
        }

        entity.DueDate = input.DueDate;
        entity.Periodicity = input.Periodicity;
        entity.MaintenanceType = input.MaintenanceType;
        entity.AssignToEmployeeId = input.AssignToEmployeeId;
        entity.AssignTo = input.AssignTo;
        entity.AssignToName = input.AssignToName;
        entity.HasCertificate = input.HasCertificate;
        entity.CertificateDetails = input.CertificateDetails;
        entity.Cost = input.Cost;
        entity.Remarks = input.Remarks;
        entity.Description = input.Description;
        entity.CertificateNo = input.CertificateNo;

        entity.CheckOverdue(MalaysiaTime.Now);
        await Repository.UpdateAsync(entity, autoSave: true);
        return ObjectMapper.Map<AssetMaintenanceLog, AssetMaintenanceLogDto>(entity);
    }

    [Authorize(MyERPPermissions.AssetMaintenanceLogs.Delete)]
    public override async Task DeleteAsync(Guid id)
    {
        var entity = await Repository.GetAsync(id);
        if (entity.Status == AssetMaintenanceStatus.Completed || entity.Status == AssetMaintenanceStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "AssetMaintenanceLog")
                .WithData("status", entity.Status.ToString());
        }

        await Repository.DeleteAsync(entity, autoSave: true);
    }

    [Authorize(MyERPPermissions.AssetMaintenanceLogs.Complete)]
    public async Task<AssetMaintenanceLogDto> CompleteAsync(Guid id, CompleteAssetMaintenanceLogDto input)
    {
        var log = await Repository.GetAsync(id);
        log.Complete(
            input.CompletionDate,
            input.ActionsPerformed,
            input.Cost,
            input.HasCertificate,
            input.CertificateDetails,
            input.Remarks);

        if (!string.IsNullOrWhiteSpace(input.CertificateNo))
        {
            log.CertificateNo = input.CertificateNo;
        }

        // Update parent maintenance task
        var maintenanceQuery = await _maintenanceRepository.WithDetailsAsync(m => m.Tasks);
        var maintenance = await AsyncExecuter.FirstOrDefaultAsync(maintenanceQuery.Where(m => m.Id == log.AssetMaintenanceId));
        if (maintenance != null)
        {
            var task = maintenance.Tasks.FirstOrDefault(t => t.Id == log.AssetMaintenanceTaskId);
            if (task != null)
            {
                task.UpdateOnCompletion(input.CompletionDate);
                await _maintenanceRepository.UpdateAsync(maintenance, autoSave: true);

                // Auto-create next planned maintenance log if not Random and within EndDate
                if (task.Periodicity != MaintenancePeriodicity.Random && task.NextDueDate.HasValue)
                {
                    var nextLog = new AssetMaintenanceLog(
                        GuidGenerator.Create(),
                        log.CompanyId,
                        maintenance.Id,
                        task.Id,
                        log.AssetId,
                        task.MaintenanceTask,
                        task.NextDueDate.Value,
                        task.Periodicity)
                    {
                        AssetName = log.AssetName,
                        ItemId = log.ItemId,
                        ItemCode = log.ItemCode,
                        ItemName = log.ItemName,
                        MaintenanceType = task.MaintenanceType,
                        AssignToEmployeeId = task.AssignToEmployeeId,
                        AssignTo = task.AssignTo,
                        AssignToName = task.AssignToName,
                        HasCertificate = task.CertificateRequired,
                        Description = task.Description,
                        CertificateNo = task.CertificateNo,
                    };
                    nextLog.CheckOverdue(MalaysiaTime.Today);
                    await Repository.InsertAsync(nextLog, autoSave: false);
                }
            }
        }

        await Repository.UpdateAsync(log, autoSave: true);

        // Update asset status: exit InMaintenance if no open due logs remain - ERPNext PR #59998 / commit 730bb168b7
        var hasDueLogs = await Repository.AnyAsync(l =>
            l.AssetId == log.AssetId &&
            l.Id != log.Id &&
            (l.Status == AssetMaintenanceStatus.Planned || l.Status == AssetMaintenanceStatus.Overdue) &&
            l.DueDate.Date <= MalaysiaTime.Today);
        if (!hasDueLogs)
        {
            var asset = await _assetRepository.FindAsync(log.AssetId);
            if (asset != null && asset.Status == AssetStatus.InMaintenance)
            {
                asset.ResetMaintenanceStatus();
                await _assetRepository.UpdateAsync(asset);
            }
        }

        await LogDocumentActivityAsync(log, "Completed", "Planned", log.Status.ToString(), $"Completed Asset Maintenance Log for {log.MaintenanceTask}");
        return ObjectMapper.Map<AssetMaintenanceLog, AssetMaintenanceLogDto>(log);
    }

    [Authorize(MyERPPermissions.AssetMaintenanceLogs.Cancel)]
    public async Task<AssetMaintenanceLogDto> CancelAsync(Guid id)
    {
        var entity = await Repository.GetAsync(id);
        var wasCompleted = entity.Status == AssetMaintenanceStatus.Completed;
        var completedDate = entity.CompletionDate;
        var originalDueDate = entity.DueDate;
        var cancelledCreationTime = entity.CreationTime;

        entity.Cancel();
        await Repository.UpdateAsync(entity, autoSave: true);

        var maintenanceQuery = await _maintenanceRepository.WithDetailsAsync(m => m.Tasks);
        var maintenance = await AsyncExecuter.FirstOrDefaultAsync(maintenanceQuery.Where(m => m.Id == entity.AssetMaintenanceId));
        var task = maintenance?.Tasks.FirstOrDefault(t => t.Id == entity.AssetMaintenanceTaskId);

        if (maintenance != null && task != null)
        {
            if (wasCompleted)
            {
                // Per ERPNext asset_maintenance_log.py on_cancel() -> revert_maintenance_task()
                var taskLogs = await Repository.GetListAsync(l =>
                    l.AssetMaintenanceTaskId == task.Id && l.Id != entity.Id);

                var droveSchedule = task.LastCompletionDate.HasValue
                    && completedDate.HasValue
                    && task.LastCompletionDate.Value.Date == completedDate.Value.Date
                    && !taskLogs.Any(l =>
                        l.Status == AssetMaintenanceStatus.Completed &&
                        l.CompletionDate.HasValue &&
                        l.CompletionDate.Value.Date == completedDate.Value.Date &&
                        l.CreationTime > cancelledCreationTime);

                if (droveSchedule)
                {
                    var previousCompleted = taskLogs
                        .Where(l => l.Status == AssetMaintenanceStatus.Completed && l.CompletionDate.HasValue)
                        .OrderByDescending(l => l.CompletionDate!.Value)
                        .FirstOrDefault();

                    task.LastCompletionDate = previousCompleted?.CompletionDate;
                    task.NextDueDate = originalDueDate;
                    task.MaintenanceStatus = AssetMaintenanceStatus.Planned;
                    task.SetStatus(MalaysiaTime.Today);

                    // Cancel any auto-generated open follow-up log scheduled after this log's due date
                    foreach (var futureOpenLog in taskLogs.Where(l =>
                        (l.Status == AssetMaintenanceStatus.Planned || l.Status == AssetMaintenanceStatus.Overdue) &&
                        l.DueDate.Date > originalDueDate.Date))
                    {
                        futureOpenLog.Cancel();
                        await Repository.UpdateAsync(futureOpenLog, autoSave: false);
                    }

                    await _maintenanceRepository.UpdateAsync(maintenance, autoSave: true);
                }
            }
            else
            {
                // Per ERPNext asset_maintenance_log.py update_maintenance_task() on Cancelled status
                var hasOtherOpenLogs = await Repository.AnyAsync(l =>
                    l.AssetMaintenanceTaskId == task.Id &&
                    l.Id != entity.Id &&
                    (l.Status == AssetMaintenanceStatus.Planned || l.Status == AssetMaintenanceStatus.Overdue));

                if (!hasOtherOpenLogs)
                {
                    task.MaintenanceStatus = AssetMaintenanceStatus.Cancelled;
                    await _maintenanceRepository.UpdateAsync(maintenance, autoSave: true);
                }
            }
        }

        // Exit InMaintenance if no open due logs remain on this asset
        var hasDueLogs = await Repository.AnyAsync(l =>
            l.AssetId == entity.AssetId &&
            l.Id != entity.Id &&
            (l.Status == AssetMaintenanceStatus.Planned || l.Status == AssetMaintenanceStatus.Overdue) &&
            l.DueDate.Date <= MalaysiaTime.Today);
        if (!hasDueLogs)
        {
            var asset = await _assetRepository.FindAsync(entity.AssetId);
            if (asset != null && asset.Status == AssetStatus.InMaintenance)
            {
                asset.ResetMaintenanceStatus();
                await _assetRepository.UpdateAsync(asset, autoSave: true);
            }
        }

        await LogDocumentActivityAsync(entity, "Cancelled", wasCompleted ? "Completed" : "Planned", entity.Status.ToString(), $"Cancelled Asset Maintenance Log for {entity.MaintenanceTask}");
        return ObjectMapper.Map<AssetMaintenanceLog, AssetMaintenanceLogDto>(entity);
    }

    private async Task LogDocumentActivityAsync(
        AssetMaintenanceLog log,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        var id = LazyServiceProvider?.LazyGetService<Volo.Abp.Guids.IGuidGenerator>()?.Create() ?? Guid.NewGuid();
        var userId = LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Id;
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            id,
            "AssetMaintenanceLog",
            log.Id,
            action,
            log.CompanyId,
            log.MaintenanceTask,
            fromStatus,
            toStatus,
            userId,
            description,
            tenantId));
    }

    public async Task<List<AssetMaintenanceLogDto>> GetLogsByAssetAsync(Guid assetId)
    {
        await CheckGetPolicyAsync();
        var logs = await Repository.GetListAsync(l => l.AssetId == assetId);
        return logs.Select(ObjectMapper.Map<AssetMaintenanceLog, AssetMaintenanceLogDto>).ToList();
    }
}
