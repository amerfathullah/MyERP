using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

[Authorize(MyERPPermissions.Manufacturing.Default)]
public class JobCardAppService : ApplicationService, IJobCardAppService
{
    private readonly IRepository<JobCard, Guid> _repository;

    public JobCardAppService(IRepository<JobCard, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<JobCardDto>> GetListAsync(GetJobCardListDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.WorkOrderId.HasValue)
            query = query.Where(j => j.WorkOrderId == input.WorkOrderId.Value);
        if (input.CompanyId.HasValue)
            query = query.Where(j => j.CompanyId == input.CompanyId.Value);
        if (input.Status.HasValue)
            query = query.Where(j => j.Status == input.Status.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(j => j.WorkstationType != null && j.WorkstationType.Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(j => j.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<JobCardDto>(totalCount, items.Select(x => ObjectMapper.Map<JobCard, JobCardDto>(x)).ToList());
    }

    public async Task<JobCardDto> GetAsync(Guid id)
    {
        var jc = (await _repository.WithDetailsAsync()).First(j => j.Id == id);
        var dto = ObjectMapper.Map<JobCard, JobCardDto>(jc);
        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        dto.MaxCompletableQty = await jobCardManager.GetMaxCompletableQtyAsync(jc);
        var woRepo = LazyServiceProvider?.LazyGetService<IRepository<WorkOrder, Guid>>();
        if (woRepo != null && jc.WorkOrderId != Guid.Empty)
        {
            var wo = await woRepo.FindAsync(jc.WorkOrderId);
            if (wo != null)
            {
                dto.ProductionItemId = wo.ItemId;
            }
        }
        return dto;
    }

    [Authorize(MyERPPermissions.Manufacturing.Default)]
    public async Task<JobCardCompletionDefaultsDto> GetCompletionDefaultsAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);
        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var maxCompletable = await jobCardManager.GetMaxCompletableQtyAsync(jc);
        var (defaultCompleted, defaultPending) = jobCardManager.GetCompletionDefaults(jc, maxCompletable);

        return new JobCardCompletionDefaultsDto
        {
            JobCardId = jc.Id,
            ForQuantity = jc.ForQuantity,
            PendingQty = jc.PendingQty,
            MaxCompletableQty = maxCompletable,
            DefaultCompletedQty = defaultCompleted,
            DefaultPendingQty = defaultPending,
        };
    }

    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<JobCardDto> CreateAsync(CreateJobCardDto input)
    {
        if (input.ForQuantity <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ForQuantity");
        }

        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var wo = await woRepo.GetAsync(input.WorkOrderId);
        if (wo.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch);
        }
        if (wo.Status is WorkOrderStatus.Draft or WorkOrderStatus.Cancelled or WorkOrderStatus.Completed or WorkOrderStatus.Stopped or WorkOrderStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "WorkOrder")
                .WithData("status", wo.Status.ToString());
        }

        if (input.WorkstationId.HasValue)
        {
            var wsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Workstation, Guid>>();
            var ws = await wsRepo.GetAsync(input.WorkstationId.Value);
            if (ws.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch);
            }
        }

        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var bom = await bomRepo.GetAsync(wo.BomId, includeDetails: true);
        if (bom.Operations.Any() || bom.RoutingId.HasValue)
        {
            var operationFound = bom.Operations.Any(o => o.OperationId == input.OperationId);
            if (!operationFound && bom.RoutingId.HasValue)
            {
                var routingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Routing, Guid>>();
                var routing = await routingRepo.FindAsync(bom.RoutingId.Value, includeDetails: true);
                operationFound = routing?.Operations.Any(o => o.OperationId == input.OperationId) == true;
            }

            if (!operationFound)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Operation {input.OperationId} does not belong to Work Order BOM {bom.BomNumber}.");
            }
        }

        if (!input.IsCorrective)
        {
            await ValidateJobCardQtyAsync(wo.Id, input.OperationId, input.ForQuantity, wo.Quantity, wo.CompanyId);
        }

        // Per ERPNext PR #70560: keep BomOperationId in step with the operation and sequence
        var matchedBomOp = bom.Operations.FirstOrDefault(o => o.OperationId == input.OperationId && o.SequenceId == input.SequenceId)
            ?? bom.Operations.FirstOrDefault(o => o.OperationId == input.OperationId);

        var jc = new JobCard(GuidGenerator.Create(), input.CompanyId, input.WorkOrderId,
            input.OperationId, input.ForQuantity, input.SequenceId, CurrentTenant.Id)
        {
            BomOperationId = matchedBomOp?.Id,
            WorkstationId = input.WorkstationId,
            PlannedTimeInMins = input.PlannedTimeInMins,
            IsCorrective = input.IsCorrective,
            BatchSplit = input.BatchSplit,
            WeightPerPiece = input.WeightPerPiece,
        };

        // Per ERPNext PR #67472 (commits 51abb93bdb, 38b5cbe21a): corrective Job Card keeps manual rate
        // when workstation matches its amended/source card, and pulls the new workstation rate when changed.
        if (jc.IsCorrective)
        {
            Guid? sourceWorkstationId = null;
            var referenceCardId = input.AmendedFromId ?? input.ForJobCardId;
            if (referenceCardId.HasValue)
            {
                var refCard = await _repository.FindAsync(referenceCardId.Value);
                sourceWorkstationId = refCard?.WorkstationId;
            }

            decimal? wsHourRate = null;
            if (jc.WorkstationId.HasValue && jc.WorkstationId != sourceWorkstationId)
            {
                var wsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Workstation, Guid>>();
                var ws = await wsRepo.FindAsync(jc.WorkstationId.Value);
                wsHourRate = ws?.HourRate;
            }

            jc.HourRate = JobCardManager.ResolveCorrectiveJobCardHourRate(
                input.HourRate ?? 0m,
                jc.WorkstationId,
                sourceWorkstationId,
                wsHourRate);
        }
        else if (input.HourRate.HasValue)
        {
            jc.HourRate = input.HourRate.Value;
        }
        else if (jc.WorkstationId.HasValue)
        {
            var wsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Workstation, Guid>>();
            var ws = await wsRepo.FindAsync(jc.WorkstationId.Value);
            if (ws != null)
            {
                jc.HourRate = ws.HourRate;
            }
        }

        if (input.SecondaryItems != null && input.SecondaryItems.Count > 0)
        {
            foreach (var sec in input.SecondaryItems)
            {
                jc.AddSecondaryItem(
                    sec.ItemId,
                    sec.ItemName,
                    sec.StockQty,
                    sec.StockUom,
                    sec.SecondaryItemType,
                    sec.Description,
                    sec.BomSecondaryItemId,
                    sec.Idx);
            }
        }
        else
        {
            JobCardManager.PopulateSecondaryItemsFromBom(jc, bom, jc.ForQuantity);
        }

        await _repository.InsertAsync(jc);

        // Workstation scheduling: compute time slot for capacity planning
        // Per DO-NOT: "Skip workstation holiday enforcement on Job Card scheduling"
        if (jc.WorkstationId.HasValue && jc.PlannedTimeInMins > 0)
        {
            var schedulingService = LazyServiceProvider
                .LazyGetRequiredService<WorkstationSchedulingService>();
            var slot = await schedulingService.ScheduleJobCardAsync(
                jc.WorkstationId.Value, jc.CompanyId,
                jc.PlannedTimeInMins, DateTime.UtcNow);

            if (slot.Status == ScheduleStatus.NoCapacity)
            {
                Logger.LogWarning(
                    "No workstation capacity for JobCard {JobCardId} within planning window",
                    jc.Id);
            }
        }

        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> UpdateAsync(Guid id, CreateJobCardDto input)
    {
        if (input.ForQuantity <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ForQuantity");
        }

        var jc = await _repository.GetAsync(id);
        if (jc.Status is not (JobCardStatus.Open or JobCardStatus.PartiallyTransferred or JobCardStatus.MaterialTransferred))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "JobCard")
                .WithData("status", jc.Status.ToString());

        if (input.CompanyId != default && jc.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("jobCardCompany", jc.CompanyId)
                .WithData("inputCompany", input.CompanyId);
        }

        if (input.WorkOrderId != default && input.WorkOrderId != jc.WorkOrderId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "WorkOrderId cannot be changed on existing Job Card.");
        }

        var woRepoForUpdate = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var woForUpdate = await woRepoForUpdate.GetAsync(jc.WorkOrderId);
        if (woForUpdate.Status is WorkOrderStatus.Cancelled or WorkOrderStatus.Completed or WorkOrderStatus.Stopped or WorkOrderStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "WorkOrder")
                .WithData("status", woForUpdate.Status.ToString());
        }

        var previousWorkstationId = jc.WorkstationId;
        Workstation? updatedWorkstation = null;
        if (input.WorkstationId.HasValue && input.WorkstationId != jc.WorkstationId)
        {
            var wsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Workstation, Guid>>();
            updatedWorkstation = await wsRepo.GetAsync(input.WorkstationId.Value);
            if (updatedWorkstation.CompanyId != jc.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch);
            }
        }

        if (!jc.IsCorrective && input.ForQuantity != jc.ForQuantity)
        {
            await ValidateJobCardQtyAsync(jc.WorkOrderId, jc.OperationId, input.ForQuantity, woForUpdate.Quantity, jc.CompanyId, excludeJobCardId: jc.Id);
        }

        var sequenceChanged = jc.SequenceId != input.SequenceId;
        jc.WorkstationId = input.WorkstationId;
        jc.PlannedTimeInMins = input.PlannedTimeInMins;
        jc.ForQuantity = input.ForQuantity;
        jc.SequenceId = input.SequenceId;
        jc.BatchSplit = input.BatchSplit;
        jc.WeightPerPiece = input.WeightPerPiece;

        // Per ERPNext PR #70560: keep BomOperationId aligned when sequence changes or was unset
        if (!jc.BomOperationId.HasValue || sequenceChanged)
        {
            var bomRepoForUpdate = LazyServiceProvider?.LazyGetService<IRepository<BillOfMaterials, Guid>>();
            if (bomRepoForUpdate != null)
            {
                var bomForUpdate = await bomRepoForUpdate.FindAsync(woForUpdate.BomId, includeDetails: true);
                var matchedOp = bomForUpdate?.Operations.FirstOrDefault(o => o.OperationId == jc.OperationId && o.SequenceId == jc.SequenceId)
                    ?? bomForUpdate?.Operations.FirstOrDefault(o => o.OperationId == jc.OperationId);
                if (matchedOp != null)
                {
                    jc.BomOperationId = matchedOp.Id;
                }
            }
        }

        // Per ERPNext PR #67472: corrective Job Card keeps manual rate until workstation changes
        if (jc.IsCorrective)
        {
            jc.HourRate = JobCardManager.ResolveCorrectiveJobCardHourRate(
                input.HourRate ?? jc.HourRate,
                jc.WorkstationId,
                previousWorkstationId,
                updatedWorkstation?.HourRate);
        }
        else if (input.HourRate.HasValue)
        {
            jc.HourRate = input.HourRate.Value;
        }
        else if (updatedWorkstation != null)
        {
            jc.HourRate = updatedWorkstation.HourRate;
        }

        if (input.SecondaryItems != null)
        {
            jc.ClearSecondaryItems();
            foreach (var sec in input.SecondaryItems)
            {
                jc.AddSecondaryItem(
                    sec.ItemId,
                    sec.ItemName,
                    sec.StockQty,
                    sec.StockUom,
                    sec.SecondaryItemType,
                    sec.Description,
                    sec.BomSecondaryItemId,
                    sec.Idx);
            }
        }

        // Per ERPNext PR #62432 (commit 1a1d836258): unstarted draft Job Cards without time logs
        // or process loss can be edited before prior operations begin; cards with time logs or
        // process loss enforce operation sequence order on save.
        if (JobCardManager.ShouldValidateSequenceOnSave(
            isSubmitted: false,
            isMakeTimeLogAction: false,
            hasTimeLogs: jc.TimeLogs.Any(),
            processLossQty: jc.ProcessLossQty))
        {
            var jobCardManager = LazyServiceProvider?.LazyGetService<JobCardManager>();
            if (jobCardManager != null)
            {
                await jobCardManager.ValidatePreviousOperationManufacturedAsync(
                    jc,
                    jc.CompletedQty > 0 ? jc.CompletedQty : jc.ForQuantity);
            }
        }

        await _repository.UpdateAsync(jc);
        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    /// <summary>
    /// Per ERPNext Job Card validate_job_card_qty/get_allowed_wo_qty: the sum of ForQuantity
    /// across every non-cancelled Job Card for a given Work Order + operation must not exceed
    /// the Work Order's quantity plus the configured overproduction percentage. Without this,
    /// Job Cards could be planned (not just completed) far beyond what the Work Order calls for,
    /// with no guard until production was actually recorded at completion time.
    /// </summary>
    private async Task ValidateJobCardQtyAsync(Guid workOrderId, Guid operationId, decimal forQuantity, decimal woQuantity, Guid companyId, Guid? excludeJobCardId = null)
    {
        var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var settingsQ = await settingsRepo.GetQueryableAsync();
        var settings = settingsQ.FirstOrDefault(s => s.CompanyId == companyId);
        var overproductionPct = settings?.OverproductionPercentage ?? 5m;
        var allowedQty = woQuantity + (woQuantity * overproductionPct / 100m);

        var jcQuery = await _repository.GetQueryableAsync();
        var existingQty = jcQuery
            .Where(j => j.WorkOrderId == workOrderId && j.OperationId == operationId && j.Status != JobCardStatus.Cancelled && !j.IsCorrective)
            .Where(j => !excludeJobCardId.HasValue || j.Id != excludeJobCardId.Value)
            .Sum(j => (decimal?)(j.ForQuantity - j.PendingQty)) ?? 0m;

        // Per ERPNext PR #67484 (commit 12c81a9dd5): compare total planned Job Card qty against
        // allowed WO qty at field precision without subtracting completed_qty.
        if (Math.Round(existingQty + forQuantity, 4) > Math.Round(allowedQty, 4))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Job Card quantity ({existingQty + forQuantity}) exceeds the allowed quantity ({allowedQty}) for this Work Order operation. Increase the overproduction percentage in Manufacturing Settings or reduce the Job Card quantity.");
        }
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> StartAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);

        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        await jobCardManager.ValidateWorkOrderNotClosedAsync(jc, woRepo);
        await jobCardManager.ValidateMaterialTransferAsync(jc, woRepo);
        await jobCardManager.ValidatePreviousOperationManufacturedAsync(jc);
        await jobCardManager.ValidateCapacityAsync(jc);

        jc.Start();
        await _repository.UpdateAsync(jc);

        var woManager = LazyServiceProvider.LazyGetRequiredService<WorkOrderManager>();
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var wo = await woRepo.GetAsync(jc.WorkOrderId);
        await woManager.UpdateActualDatesAsync(wo, seRepo, _repository);
        await woRepo.UpdateAsync(wo, autoSave: true);

        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> AddTimeLogAsync(Guid id, AddTimeLogDto input)
    {
        if (input.ToTime < input.FromTime)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        var jc = (await _repository.WithDetailsAsync()).First(j => j.Id == id);
        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        await jobCardManager.ValidateWorkOrderNotClosedAsync(jc, woRepo);

        // Per ERPNext PR #62432 (commit 1a1d836258): adding a time log always enforces sequence order.
        if (JobCardManager.ShouldValidateSequenceOnSave(
            isSubmitted: false,
            isMakeTimeLogAction: true,
            hasTimeLogs: jc.TimeLogs.Any(),
            processLossQty: jc.ProcessLossQty))
        {
            await jobCardManager.ValidatePreviousOperationManufacturedAsync(
                jc,
                input.CompletedQty > 0 ? input.CompletedQty : jc.ForQuantity);
        }

        if (jc.WorkstationId.HasValue)
        {
            var schedulingService = LazyServiceProvider.LazyGetRequiredService<WorkstationSchedulingService>();
            await schedulingService.ValidateNoOverlapAsync(jc.WorkstationId.Value, input.FromTime, input.ToTime, jc.Id);
        }

        jc.AddTimeLog(input.FromTime, input.ToTime, input.CompletedQty);
        if (input.ProcessLossQty.HasValue && input.ProcessLossQty.Value > 0)
        {
            jc.SetProcessLossQty(jc.ProcessLossQty + input.ProcessLossQty.Value);
        }
        if (input.PendingQty.HasValue && input.PendingQty.Value >= 0)
        {
            jc.SetPendingQty(input.PendingQty.Value);
        }
        await _repository.UpdateAsync(jc);
        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> CompleteAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);

        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        await jobCardManager.ValidateWorkOrderNotClosedAsync(jc, woRepo);
        await jobCardManager.ValidateMaterialTransferAsync(jc, woRepo);
        // Per ERPNext PR #60275 / PR #58256: validate completed quantity against previous operation
        await jobCardManager.ValidatePreviousOperationManufacturedAsync(jc, jc.CompletedQty > 0 ? jc.CompletedQty : jc.ForQuantity);
        // Per ERPNext PR #60650 (commit e98a4a6aec): validate completed quantity against later operations
        await jobCardManager.ValidateLaterOperationsAsync(jc, targetCompletedQty: jc.CompletedQty > 0 ? jc.CompletedQty : jc.ForQuantity);

        var settingsRepoForTimeLogs = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var mfgSettings = await settingsRepoForTimeLogs.FindAsync(s => s.CompanyId == jc.CompanyId);
        if (mfgSettings?.EnforceTimeLogs == true && !jc.TimeLogs.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.JobCardTimeLogRequired);
        }

        // Validate From Time and To Time are present on all time logs (ERPNext PR #47325 / commit 7499c25a3c)
        foreach (var row in jc.TimeLogs)
        {
            if (row.FromTime == default || row.ToTime == default || row.ToTime <= row.FromTime)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "From Time and To Time fields are required and To Time must be after From Time.");
            }
        }

        jc.Complete();
        var wo = await woRepo.GetAsync(jc.WorkOrderId, includeDetails: true);
        await jobCardManager.ValidateInputFromPreviousOperationsAsync(jc, wo.TrackSemiFinishedGoods);
        await _repository.UpdateAsync(jc);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "JobCard", jc.Id,
            "Completed", jc.CompanyId,
            jc.Id.ToString(), "InProcess", "Completed", CurrentUser.Id,
            $"Job Card for sequence {jc.SequenceId} completed ({jc.CompletedQty} qty)", CurrentTenant.Id));

        // Update Work Order produced qty using bottleneck formula (MIN across operations)
        var jcManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();

        // Roll up process loss to Work Order for semi-finished goods tracking (ERPNext PR #57895 / commit 0eb61c9fac)
        if (wo.TrackSemiFinishedGoods)
        {
            var jcQ = await _repository.GetQueryableAsync();
            var totalProcessLoss = jcQ
                .Where(c => c.WorkOrderId == wo.Id && (c.Status == JobCardStatus.Completed || c.Id == jc.Id))
                .Sum(c => c.ProcessLossQty);
            wo.SetProcessLossQty(totalProcessLoss);
            await woRepo.UpdateAsync(wo, autoSave: true);
        }

        var completedQty = await jcManager.GetWorkOrderCompletedQtyAsync(wo.Id, wo.Quantity);

        // Only process if bottleneck qty exceeds what WO already recorded
        if (completedQty > wo.ProducedQuantity)
        {
            var delta = completedQty - wo.ProducedQuantity;

            // Read overproduction percentage from ManufacturingSettings
            var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
            var settingsQ = await settingsRepo.GetQueryableAsync();
            var settings = settingsQ.FirstOrDefault(s => s.CompanyId == wo.CompanyId);
            var overproductionPct = settings?.OverproductionPercentage ?? 5m;

            wo.RecordProduction(delta, overproductionPercentage: overproductionPct);

            // Build a real Manufacture Stock Entry instead of moving stock directly — mirrors
            // the round-58f fix already applied to ManufacturingAppService.RecordProductionAsync.
            // Moving stock via valuationService/binService straight through here (as this method
            // used to) creates SLE/Bin movement with NO backing Stock Entry document and NO GL
            // posting at all, silently skipping both the audit trail and the accounting impact
            // for every unit produced through Job Card completion (round-78 fix).
            var postingOrchestrator = LazyServiceProvider
                .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
            await postingOrchestrator.ValidatePostingPeriodAsync(wo.CompanyId, MalaysiaTime.Now, "WorkOrder");

            var valuationService = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockValuationService>();
            var binService = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.BinService>();
            var numberGen = LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>();

            var entry = new Inventory.Entities.StockEntry(
                GuidGenerator.Create(), wo.CompanyId, StockEntryType.Manufacture,
                MalaysiaTime.Today, CurrentTenant.Id)
            {
                WorkOrderId = wo.Id,
                JobCardId = jc.Id,
                WeightPerPiece = jc.BatchSplit && jc.WeightPerPiece.HasValue ? jc.WeightPerPiece.Value : 0m,
                EntryNumber = await numberGen.GenerateAsync("SE", wo.CompanyId),
                FgCompletedQty = delta,
                Notes = $"Production recorded — WO {wo.WorkOrderNumber} (Job Card {jc.Id} completion)",
            };

            decimal totalRmCost = 0;
            var productionRatio = wo.Quantity > 0 ? delta / wo.Quantity : 0m;

            // Consume raw materials proportionally from WIP warehouse (when transferred) or Source warehouse (when SkipTransfer)
            foreach (var item in wo.RequiredItems)
            {
                var issueQty = Math.Round(item.RequiredQuantity * productionRatio, 4);
                var warehouseId = (wo.SkipTransfer && !wo.FromWipWarehouse)
                    ? (item.SourceWarehouseId ?? wo.SourceWarehouseId)
                    : (wo.WipWarehouseId ?? item.SourceWarehouseId ?? wo.SourceWarehouseId);
                if (issueQty > 0 && warehouseId.HasValue)
                {
                    var rmBalance = await valuationService.GetCurrentBalanceAsync(item.ItemId, warehouseId.Value);
                    var rmRate = rmBalance.ValuationRate;
                    totalRmCost += issueQty * rmRate;

                    entry.AddItem(
                        itemId: item.ItemId, quantity: issueQty,
                        sourceWarehouseId: warehouseId.Value, targetWarehouseId: null,
                        valuationRate: rmRate);

                    var releaseQty = item.CalculateProductionReservationReleaseForConsumption(issueQty);
                    if (releaseQty > 0m)
                    {
                        var reserveWarehouseId = item.SourceWarehouseId ?? wo.SourceWarehouseId ?? warehouseId.Value;
                        await binService.UpdateReservedQtyForProductionAsync(
                            item.ItemId, reserveWarehouseId, -releaseQty, wo.TenantId);
                    }

                    item.ConsumedQuantity += issueQty;
                }
            }

            // Operating cost from BOM operations (ERPNext PR #59804 / commit 27a344c438)
            var bomRepoForSec = LazyServiceProvider.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>();
            var bomWithSec = (await bomRepoForSec.WithDetailsAsync(b => b.SecondaryItems))
                .FirstOrDefault(b => b.Id == wo.BomId);
            var bomForSec = bomWithSec ?? await bomRepoForSec.FindAsync(wo.BomId);
            var unitOperatingCost = (bomForSec?.Quantity > 0 && bomForSec.OperatingCost > 0)
                ? bomForSec.OperatingCost / bomForSec.Quantity
                : 0m;
            var opCost = Math.Round(unitOperatingCost * delta, 4);
            if (opCost > 0)
            {
                entry.TotalAdditionalCosts += opCost;
            }

            // Additional operating cost from Work Order (ERPNext PR #62257 / commit 454fbb3182)
            // Book additional operating cost only on the work order finished good item entry
            if (wo.AdditionalOperatingCost > 0 && wo.Quantity > 0 &&
                (!jc.FinishedGoodItemId.HasValue || jc.FinishedGoodItemId.Value == wo.ItemId))
            {
                var addlCost = Math.Round((wo.AdditionalOperatingCost / wo.Quantity) * delta, 4);
                if (addlCost > 0)
                {
                    entry.TotalAdditionalCosts += addlCost;
                }
            }

            // Resolve secondary item valuation rates and RM cost allocation before pricing FG (ERPNext PR #59436 / #59021)
            decimal allocatedSecondaryCost = 0m;
            var resolvedSecondaryEntries = new System.Collections.Generic.List<(JobCardSecondaryItem Sec, Guid WarehouseId, decimal Rate, BomSecondaryItem? BomSec)>();
            foreach (var sec in jc.SecondaryItems)
            {
                if (sec.StockQty <= 0) continue;
                var bomSec = bomForSec?.SecondaryItems?.FirstOrDefault(b =>
                    (sec.BomSecondaryItemId.HasValue && b.Id == sec.BomSecondaryItemId.Value) ||
                    (b.ItemId == sec.ItemId && b.SecondaryItemType == sec.SecondaryItemType));
                var secWarehouseId = bomSec?.WarehouseId ?? (sec.SecondaryItemType == SecondaryItemType.Scrap
                    ? (wo.ScrapWarehouseId ?? bomForSec?.ScrapWarehouseId ?? wo.FgWarehouseId)
                    : wo.FgWarehouseId);
                if (!secWarehouseId.HasValue) continue;

                decimal secRate = 0m;
                if (bomSec != null && bomSec.CostAllocationPercentage > 0 &&
                    bomSec.ValuationType == SecondaryItemValuationType.PercentageOfComponentCost)
                {
                    var secCost = Math.Round(totalRmCost * (bomSec.CostAllocationPercentage / 100m), 4);
                    allocatedSecondaryCost += secCost;
                    secRate = Math.Round(secCost / sec.StockQty, 4);
                }
                else if (bomSec != null && bomSec.ValuationType == SecondaryItemValuationType.Manual && bomSec.Rate > 0)
                {
                    secRate = bomSec.Rate;
                }
                else
                {
                    var secBalance = await valuationService.GetCurrentBalanceAsync(sec.ItemId, secWarehouseId.Value);
                    secRate = secBalance.ValuationRate > 0 ? secBalance.ValuationRate : (bomSec?.Rate ?? 0m);
                }

                resolvedSecondaryEntries.Add((sec, secWarehouseId.Value, secRate, bomSec));
            }

            // Receive finished goods at absorbed cost (net of RM cost allocated to secondary items)
            if (wo.FgWarehouseId.HasValue && delta > 0)
            {
                var fgCost = Math.Max(0m, totalRmCost - allocatedSecondaryCost);
                var fgRate = fgCost / delta;

                entry.AddItem(
                    itemId: wo.ItemId, quantity: delta,
                    sourceWarehouseId: null, targetWarehouseId: wo.FgWarehouseId.Value,
                    valuationRate: fgRate, isFinishedItem: true);

                await binService.UpdatePlannedQtyAsync(
                    wo.ItemId, wo.FgWarehouseId.Value, -delta, wo.TenantId);
            }

            // Add secondary items from Job Card (scrap, co-product, by-product) per ERPNext PR #59436 / commit 1d1562a68e
            foreach (var (sec, secWarehouseId, secRate, bomSec) in resolvedSecondaryEntries)
            {
                entry.AddItem(
                    itemId: sec.ItemId,
                    quantity: sec.StockQty,
                    sourceWarehouseId: null,
                    targetWarehouseId: secWarehouseId,
                    valuationRate: secRate,
                    secondaryItemType: sec.SecondaryItemType.ToString(),
                    valuationType: bomSec?.ValuationType,
                    bomSecondaryItemId: sec.BomSecondaryItemId ?? bomSec?.Id,
                    processLossPercentage: bomSec?.ProcessLossPercentage ?? 0m);
            }

            if (entry.TotalAdditionalCosts > 0)
            {
                Inventory.DomainServices.StockEntryManager.DistributeAdditionalCosts(entry);
            }

            var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
            await seRepo.InsertAsync(entry, autoSave: true);

            if (entry.WeightPerPiece > 0)
            {
                var batchSplitManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.BatchSplitManager>();
                await batchSplitManager.ProcessBatchSplitAsync(entry, jc);
            }

            // Submit + post the entry: StockPostingService creates the SLE/Bin movement,
            // DocumentPostingOrchestrator posts the GL Journal Entry, then the entry itself is
            // persisted so this production event is auditable via the normal Stock Entry list.
            entry.Submit();
            entry.Post();
            var stockPostingService = LazyServiceProvider
                .LazyGetRequiredService<Inventory.DomainServices.StockPostingService>();
            await stockPostingService.PostStockEntryAsync(entry);
            await FlushPendingChangesAsync();
            await postingOrchestrator.PostStockEntryAsync(entry);

            await seRepo.UpdateAsync(entry, autoSave: true);

            await woRepo.UpdateAsync(wo, autoSave: true);
        }

        var woManagerFinal = LazyServiceProvider.LazyGetRequiredService<WorkOrderManager>();
        var seRepoFinal = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        await woManagerFinal.UpdateActualDatesAsync(wo, seRepoFinal, _repository);
        await woRepo.UpdateAsync(wo, autoSave: true);

        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    /// <summary>
    /// Flushes pending changes (e.g. StockPostingService's just-inserted SLEs) to the DB without
    /// completing/committing the ambient UnitOfWork — needed before
    /// DocumentPostingOrchestrator.PostStockEntryAsync's own SLE query, which otherwise sees zero
    /// rows and silently skips building the GL Journal Entry. Same helper as
    /// ManufacturingAppService.FlushPendingChangesAsync.
    /// </summary>
    private async Task FlushPendingChangesAsync()
    {
        var uowManager = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Uow.IUnitOfWorkManager>();
        if (uowManager.Current != null)
        {
            await uowManager.Current.SaveChangesAsync();
        }
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> CancelAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);
        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        await jobCardManager.ValidateLaterOperationsAsync(jc, targetCompletedQty: 0m);

        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var wo = (await woRepo.WithDetailsAsync()).FirstOrDefault(w => w.Id == jc.WorkOrderId)
            ?? await woRepo.FindAsync(jc.WorkOrderId);

        // Per ERPNext CLOSED_WORK_ORDER_STATUSES ("Closed", "Stopped"): cannot cancel Job Card on Closed/Stopped WO
        if (wo != null && (wo.Status == WorkOrderStatus.Closed || wo.Status == WorkOrderStatus.Stopped))
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Cannot cancel Job Card when linked Work Order is {wo.Status}.");
        }

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var linkedManufactureEntries = (await seRepo.WithDetailsAsync())
            .Where(s => s.JobCardId == jc.Id
                && s.EntryType == StockEntryType.Manufacture
                && (s.Status == DocumentStatus.Submitted || s.Status == DocumentStatus.Posted))
            .ToList();
        if (linkedManufactureEntries.Count == 0)
        {
            linkedManufactureEntries = (await seRepo.GetQueryableAsync())
                .Where(s => s.JobCardId == jc.Id
                    && s.EntryType == StockEntryType.Manufacture
                    && (s.Status == DocumentStatus.Submitted || s.Status == DocumentStatus.Posted))
                .ToList();
        }

        if (linkedManufactureEntries.Count > 0)
        {
            var postingOrchestrator = LazyServiceProvider
                .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
            var repostGuard = LazyServiceProvider.LazyGetService<StockRepostGuardService>();
            var stockPostingService = LazyServiceProvider.LazyGetRequiredService<StockPostingService>();
            var binService = LazyServiceProvider.LazyGetService<BinService>();

            foreach (var se in linkedManufactureEntries)
            {
                await postingOrchestrator.ValidatePostingPeriodAsync(se.CompanyId, se.PostingDate, "StockEntry");
                if (repostGuard != null)
                {
                    await repostGuard.ValidateCanCancelVoucherAsync("StockEntry", se.Id);
                }
            }

            foreach (var se in linkedManufactureEntries)
            {
                if (se.WeightPerPiece > 0)
                {
                    var batchSplitManager = LazyServiceProvider.LazyGetRequiredService<BatchSplitManager>();
                    await batchSplitManager.CancelBatchSplitAsync(se);
                }

                await stockPostingService.ReverseStockEntryAsync(se);
                await FlushPendingChangesAsync();
                await postingOrchestrator.ReverseGlForDocumentAsync("StockEntry", se.Id);

                se.Cancel();
                await seRepo.UpdateAsync(se, autoSave: true);

                if (wo != null)
                {
                    // Roll back consumed raw material quantities on Work Order (mirrors StockEntryAppService.CancelAsync)
                    foreach (var rmItem in se.Items.Where(i => i.SourceWarehouseId.HasValue && !i.IsFinishedItem && !i.TargetWarehouseId.HasValue))
                    {
                        var rmStockQty = rmItem.StockQty > 0 ? rmItem.StockQty : rmItem.Quantity;
                        WorkOrderManager.DistributeConsumedQuantity(
                            wo, rmItem.ItemId, rmItem.SourceWarehouseId, rmStockQty, isDeduction: true);
                    }

                    var fgQty = se.Items
                        .Where(i => i.IsFinishedItem && i.ItemId == wo.ItemId && i.TargetWarehouseId.HasValue)
                        .Sum(i => i.StockQty > 0 ? i.StockQty : i.Quantity);

                    if (fgQty > 0)
                    {
                        wo.ReverseProduction(fgQty, processLoss: se.ProcessLossQty);

                        if (wo.FgWarehouseId.HasValue && binService != null)
                        {
                            await binService.UpdatePlannedQtyAsync(
                                wo.ItemId, wo.FgWarehouseId.Value, fgQty, wo.TenantId);
                        }

                        if (binService != null)
                        {
                            foreach (var rmItem in se.Items.Where(i => i.SourceWarehouseId.HasValue && !i.IsFinishedItem && !i.TargetWarehouseId.HasValue))
                            {
                                var woReq = wo.RequiredItems.FirstOrDefault(r => r.ItemId == rmItem.ItemId);
                                if (woReq != null && woReq.StockReservedQty > 0)
                                {
                                    var restoreQty = Math.Min(rmItem.StockQty > 0 ? rmItem.StockQty : rmItem.Quantity, woReq.StockReservedQty);
                                    if (restoreQty > 0)
                                    {
                                        await binService.UpdateReservedQtyForProductionAsync(
                                            rmItem.ItemId, rmItem.SourceWarehouseId!.Value, restoreQty, wo.TenantId);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        jc.Cancel();
        await _repository.UpdateAsync(jc);

        if (wo != null)
        {
            if (wo.TrackSemiFinishedGoods && jc.ProcessLossQty > 0)
            {
                wo.ReverseProduction(0m, processLoss: jc.ProcessLossQty);
            }

            var woManager = LazyServiceProvider.LazyGetRequiredService<WorkOrderManager>();
            await woManager.UpdateActualDatesAsync(wo, seRepo, _repository);
            await woRepo.UpdateAsync(wo, autoSave: true);

            if (wo.ProductionPlanId.HasValue && linkedManufactureEntries.Count > 0)
            {
                var planItemRepo = LazyServiceProvider.LazyGetService<IRepository<ProductionPlanItem, Guid>>();
                if (planItemRepo != null)
                {
                    var linkedPlanItem = (await planItemRepo.GetQueryableAsync())
                        .FirstOrDefault(p => p.WorkOrderId == wo.Id);
                    if (linkedPlanItem != null)
                    {
                        linkedPlanItem.ProducedQty = wo.ProducedQuantity;
                        await planItemRepo.UpdateAsync(linkedPlanItem, autoSave: true);
                    }
                }

                var planRepo = LazyServiceProvider.LazyGetService<IRepository<ProductionPlan, Guid>>();
                if (planRepo != null)
                {
                    var plan = await planRepo.FindAsync(wo.ProductionPlanId.Value, includeDetails: true);
                    if (plan != null && plan.Status != ProductionPlanStatus.Closed)
                    {
                        var allProduced = plan.PlannedItems.All(p => p.PlannedQty - p.ProducedQty < 0.0001m);
                        var openWos = (await woRepo.GetQueryableAsync())
                            .Where(w => w.ProductionPlanId == plan.Id
                                && w.Status != WorkOrderStatus.Cancelled
                                && w.Status != WorkOrderStatus.Closed)
                            .ToList();
                        var allWosCompleted = openWos.Count == 0 || openWos.All(w => w.Status == WorkOrderStatus.Completed);
                        var anyProduced = plan.PlannedItems.Any(p => p.ProducedQty > 0);
                        plan.UpdateProducedStatus(allProduced && allWosCompleted, anyProduced);
                        await planRepo.UpdateAsync(plan, autoSave: true);
                    }
                }
            }
        }

        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> HoldAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);
        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        await jobCardManager.ValidateWorkOrderNotClosedAsync(jc, woRepo);

        jc.Hold();
        await _repository.UpdateAsync(jc);
        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> ResumeAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);
        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        await jobCardManager.ValidateWorkOrderNotClosedAsync(jc, woRepo);

        jc.Resume();
        await _repository.UpdateAsync(jc);
        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    [Authorize(MyERPPermissions.Manufacturing.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);
        if (jc.Status != JobCardStatus.Open)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "JobCard")
                .WithData("status", jc.Status.ToString());
        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Gets raw materials required for a Job Card from the linked Work Order.
    /// Per ERPNext workstation.py / PR #58927: throws when Job Card has no raw materials to transfer.
    /// </summary>
    public async Task<System.Collections.Generic.List<JobCardRawMaterialDto>> GetRawMaterialsAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);
        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var matchingItems = await jobCardManager.GetRawMaterialsAsync(jc, woRepo);

        var wo = await woRepo.GetAsync(jc.WorkOrderId);
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Warehouse, Guid>>();
        var binService = LazyServiceProvider.LazyGetRequiredService<BinService>();

        var itemIds = matchingItems.Select(i => i.ItemId).Distinct().ToList();
        var items = await itemRepo.GetListAsync(i => itemIds.Contains(i.Id));
        var itemDict = items.ToDictionary(i => i.Id);

        var warehouseIds = matchingItems
            .Select(i => i.SourceWarehouseId ?? wo.SourceWarehouseId)
            .Where(w => w.HasValue)
            .Select(w => w!.Value)
            .Distinct()
            .ToList();
        var warehouses = await whRepo.GetListAsync(w => warehouseIds.Contains(w.Id));
        var whDict = warehouses.ToDictionary(w => w.Id);

        var result = new System.Collections.Generic.List<JobCardRawMaterialDto>();
        foreach (var reqItem in matchingItems)
        {
            var srcWhId = reqItem.SourceWarehouseId ?? wo.SourceWarehouseId;
            itemDict.TryGetValue(reqItem.ItemId, out var itemObj);
            Inventory.Entities.Warehouse? whObj = null;
            if (srcWhId.HasValue)
            {
                whDict.TryGetValue(srcWhId.Value, out whObj);
            }

            decimal stockQty = 0;
            if (srcWhId.HasValue)
            {
                var bin = await binService.GetOrCreateAsync(reqItem.ItemId, srcWhId.Value, wo.TenantId);
                stockQty = bin.ActualQty;
            }

            var scaledReqQty = wo.Quantity > 0
                ? JobCardManager.CalculateJobCardItemRequiredQty(reqItem.RequiredQuantity, jc.ForQuantity, wo.Quantity, 4)
                : reqItem.RequiredQuantity;
            var effectiveReqQty = Math.Max(scaledReqQty, reqItem.TransferredQuantity);

            result.Add(new JobCardRawMaterialDto
            {
                ItemId = reqItem.ItemId,
                ItemCode = itemObj?.ItemCode ?? string.Empty,
                ItemName = itemObj?.ItemName ?? reqItem.ItemName,
                Description = itemObj?.Description ?? reqItem.ItemName,
                Uom = reqItem.StockUom,
                SourceWarehouseId = srcWhId,
                SourceWarehouseName = whObj?.Name,
                WipWarehouseId = jc.WipWarehouseId ?? wo.WipWarehouseId,
                RequiredQty = effectiveReqQty,
                TransferredQty = reqItem.TransferredQuantity,
                StockQty = stockQty,
                IsAvailable = stockQty >= effectiveReqQty
            });
        }

        return result;
    }

    /// <summary>
    /// Creates a Material Transfer for Manufacture Stock Entry from a Job Card.
    /// Maps to ERPNext job_card/mapper.py make_stock_entry and PR #58927.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Create)]
    public async Task<Inventory.StockEntryDto> CreateMaterialTransferAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);
        if (jc.Status is JobCardStatus.Cancelled or JobCardStatus.Completed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "JobCard")
                .WithData("status", jc.Status.ToString());
        }

        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var wo = await woRepo.GetAsync(jc.WorkOrderId, includeDetails: true);
        if (wo.Status is WorkOrderStatus.Draft or WorkOrderStatus.Cancelled or WorkOrderStatus.Stopped or WorkOrderStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "WorkOrder")
                .WithData("status", wo.Status.ToString());
        }

        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var matchingItems = await jobCardManager.GetRawMaterialsAsync(jc, woRepo);

        if (jc.FinishedGoodItemId.HasValue && !jc.WipWarehouseId.HasValue && !wo.WipWarehouseId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                .WithData("detail", "Please set the Target Warehouse in the Job Card.");
        }

        var wipWarehouseId = jc.WipWarehouseId ?? wo.WipWarehouseId;
        if (!wipWarehouseId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                .WithData("field", "WIPWarehouse");
        }

        var numberGenerator = LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>();
        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var bom = await bomRepo.FindAsync(wo.BomId, includeDetails: true);

        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(), wo.CompanyId,
            StockEntryType.MaterialTransferForManufacture,
            MalaysiaTime.Today, CurrentTenant.Id)
        {
            WorkOrderId = wo.Id,
            JobCardId = jc.Id,
            EntryNumber = await numberGenerator.GenerateAsync("SE", wo.CompanyId),
            Notes = $"Material Transfer for Job Card {jc.Id} (WO {wo.WorkOrderNumber ?? wo.Id.ToString()})"
        };

        var mfgSettingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var mfgSettingsQ = await mfgSettingsRepo.GetQueryableAsync();
        var mfgSettings = mfgSettingsQ.FirstOrDefault(s => s.CompanyId == wo.CompanyId);
        var allowExcessTransfer = mfgSettings?.JobCardExcessTransfer ?? false;

        foreach (var reqItem in matchingItems)
        {
            var scaledReqQty = wo.Quantity > 0
                ? JobCardManager.CalculateJobCardItemRequiredQty(reqItem.RequiredQuantity, jc.ForQuantity, wo.Quantity, 4)
                : reqItem.RequiredQuantity;
            var effectiveReqQty = Math.Max(scaledReqQty, reqItem.TransferredQuantity);
            var pendingQty = effectiveReqQty - reqItem.TransferredQuantity;
            if (pendingQty <= 0 && !allowExcessTransfer) continue;

            var transferQty = pendingQty > 0 ? pendingQty : effectiveReqQty;

            var sourceWhId = reqItem.SourceWarehouseId ?? wo.SourceWarehouseId ?? bom?.SourceWarehouseId;
            if (!sourceWhId.HasValue)
            {
                throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                    .WithData("field", "SourceWarehouse");
            }

            var bomItem = bom?.Items.FirstOrDefault(b => b.ItemId == reqItem.ItemId);
            var rate = bomItem?.Rate ?? 0m;

            entry.AddItem(
                itemId: reqItem.ItemId,
                quantity: transferQty,
                sourceWarehouseId: sourceWhId.Value,
                targetWarehouseId: wipWarehouseId.Value,
                valuationRate: rate);
        }

        if (!entry.Items.Any())
        {
            throw new BusinessException("MyERP:10013")
                .WithData("reason", "All materials have already been transferred for this Job Card.");
        }

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        await seRepo.InsertAsync(entry, autoSave: true);

        var allTransferred = matchingItems.All(i => i.TransferredQuantity >= i.RequiredQuantity);
        var anyTransferred = matchingItems.Any(i => i.TransferredQuantity > 0);
        jc.UpdateTransferStatus(allTransferred, anyTransferred);
        await _repository.UpdateAsync(jc);

        return ObjectMapper.Map<Inventory.Entities.StockEntry, Inventory.StockEntryDto>(entry);
    }

    /// <summary>
    /// Creates a Material Request for raw materials required by the Job Card.
    /// Maps to ERPNext job_card/mapper.py make_material_request and job_card.js.
    /// </summary>
    [Authorize(MyERPPermissions.MaterialRequests.Create)]
    public async Task<Purchasing.DTOs.MaterialRequestDto> CreateMaterialRequestAsync(Guid id)
    {
        var jc = await _repository.GetAsync(id);
        if (jc.Status is JobCardStatus.Cancelled or JobCardStatus.Completed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "JobCard")
                .WithData("status", jc.Status.ToString());
        }

        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var wo = await woRepo.GetAsync(jc.WorkOrderId, includeDetails: true);
        if (wo.Status is WorkOrderStatus.Draft or WorkOrderStatus.Cancelled or WorkOrderStatus.Stopped or WorkOrderStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "WorkOrder")
                .WithData("status", wo.Status.ToString());
        }

        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<JobCardManager>();
        var matchingItems = await jobCardManager.GetRawMaterialsAsync(jc, woRepo);

        var mfgSettingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var mfgSettingsQ = await mfgSettingsRepo.GetQueryableAsync();
        var mfgSettings = mfgSettingsQ.FirstOrDefault(s => s.CompanyId == wo.CompanyId);
        var allowExcessTransfer = mfgSettings?.JobCardExcessTransfer ?? false;

        // PR #63370 / commit 78eacb1c02, 2173bcc660, 922e915539:
        // When excess transfer is allowed, items with 0 pending qty can still be requested.
        var candidateItems = matchingItems
            .Where(i => allowExcessTransfer || (i.RequiredQuantity - i.TransferredQuantity > 0))
            .ToList();

        if (!candidateItems.Any())
        {
            throw new BusinessException("MyERP:10013")
                .WithData("reason", "All materials have already been transferred for this Job Card.");
        }

        var targetWarehouseId = jc.WipWarehouseId ?? wo.WipWarehouseId;
        var numberGenerator = LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>();
        var mrNumber = await numberGenerator.GenerateAsync("MR", wo.CompanyId);

        var mr = new Purchasing.Entities.MaterialRequest(
            GuidGenerator.Create(), wo.CompanyId, mrNumber,
            Purchasing.MaterialRequestType.MaterialTransfer, MalaysiaTime.Today, CurrentTenant.Id)
        {
            JobCardId = jc.Id,
            WorkOrderId = wo.Id,
            TargetWarehouseId = targetWarehouseId,
            RequiredByDate = jc.StartedAt?.Date ?? MalaysiaTime.Today,
            Notes = $"Material Request for Job Card {jc.Id} (WO {wo.WorkOrderNumber ?? wo.Id.ToString()})"
        };

        foreach (var reqItem in candidateItems)
        {
            var pendingQty = reqItem.RequiredQuantity - reqItem.TransferredQuantity;
            var requestQty = pendingQty > 0 ? pendingQty : reqItem.RequiredQuantity;
            mr.AddItem(
                itemId: reqItem.ItemId,
                itemName: reqItem.ItemName,
                quantity: requestQty,
                uom: reqItem.StockUom ?? "Unit",
                warehouseId: targetWarehouseId,
                jobCardItemId: reqItem.Id);
        }

        var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.MaterialRequest, Guid>>();
        await mrRepo.InsertAsync(mr, autoSave: true);

        return ObjectMapper.Map<Purchasing.Entities.MaterialRequest, Purchasing.DTOs.MaterialRequestDto>(mr);
    }

    /// <summary>
    /// Creates a Manufacture Stock Entry for the Job Card's semi-finished good item.
    /// Per ERPNext PR #59436 (commit 1d1562a68e) / job_card.make_stock_entry_for_semi_fg_item.
    /// Includes secondary items (scrap, byproduct) recorded on the Job Card.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<Inventory.StockEntryDto> CreateStockEntryForSemiFgItemAsync(Guid id)
    {
        var jc = (await _repository.WithDetailsAsync()).First(j => j.Id == id);
        if (jc.Status != JobCardStatus.Completed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SubmitJobCardBeforeManufacture)
                .WithData("jobCardNumber", jc.Id.ToString());
        }

        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var wo = await woRepo.GetAsync(jc.WorkOrderId, includeDetails: true);
        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var bom = await bomRepo.GetAsync(wo.BomId, includeDetails: true);

        var postingOrchestrator = LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.ValidatePostingPeriodAsync(wo.CompanyId, MalaysiaTime.Now, "WorkOrder");

        var numberGen = LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>();
        var produceQty = jc.CompletedQty > 0 ? jc.CompletedQty : jc.ForQuantity;

        var targetWh = jc.WipWarehouseId ?? wo.WipWarehouseId ?? wo.FgWarehouseId;
        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(), wo.CompanyId, StockEntryType.Manufacture,
            MalaysiaTime.Today, CurrentTenant.Id)
        {
            WorkOrderId = wo.Id,
            JobCardId = jc.Id,
            EntryNumber = await numberGen.GenerateAsync("SE", wo.CompanyId),
            FgCompletedQty = produceQty,
            ProcessLossQty = jc.ProcessLossQty,
            Notes = $"Semi-FG production recorded — Job Card {jc.Id} (WO {wo.WorkOrderNumber})"
        };

        // Output semi-finished good item
        var semiFgItemId = jc.FinishedGoodItemId ?? wo.ItemId;
        if (targetWh.HasValue && produceQty > 0)
        {
            entry.AddItem(
                itemId: semiFgItemId,
                quantity: produceQty,
                sourceWarehouseId: null,
                targetWarehouseId: targetWh.Value,
                valuationRate: 0m);
        }

        // Secondary items (scrap, byproduct) from Job Card
        foreach (var sec in jc.SecondaryItems)
        {
            if (sec.StockQty <= 0) continue;
            var secWarehouseId = sec.SecondaryItemType == SecondaryItemType.Scrap
                ? (wo.ScrapWarehouseId ?? bom.ScrapWarehouseId ?? targetWh)
                : targetWh;
            if (secWarehouseId.HasValue)
            {
                entry.AddItem(
                    itemId: sec.ItemId,
                    quantity: sec.StockQty,
                    sourceWarehouseId: null,
                    targetWarehouseId: secWarehouseId.Value,
                    valuationRate: 0m,
                    secondaryItemType: sec.SecondaryItemType.ToString());
            }
        }

        // Additional operating cost from Work Order (ERPNext PR #62257 / commit 454fbb3182)
        // Semi-FG stock entry only gets additional operating cost if producing the main WO item
        if (wo.AdditionalOperatingCost > 0 && wo.Quantity > 0 &&
            (!jc.FinishedGoodItemId.HasValue || jc.FinishedGoodItemId.Value == wo.ItemId))
        {
            var addlCost = Math.Round((wo.AdditionalOperatingCost / wo.Quantity) * produceQty, 4);
            if (addlCost > 0)
            {
                entry.TotalAdditionalCosts += addlCost;
            }
        }

        if (entry.TotalAdditionalCosts > 0)
        {
            Inventory.DomainServices.StockEntryManager.DistributeAdditionalCosts(entry);
        }

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        await seRepo.InsertAsync(entry, autoSave: true);

        entry.Submit();
        entry.Post();
        var stockPostingService = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockPostingService>();
        await stockPostingService.PostStockEntryAsync(entry);
        await FlushPendingChangesAsync();
        await postingOrchestrator.PostStockEntryAsync(entry);
        await seRepo.UpdateAsync(entry, autoSave: true);

        return ObjectMapper.Map<Inventory.Entities.StockEntry, Inventory.StockEntryDto>(entry);
    }
}

