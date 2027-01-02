using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

/// <summary>
/// Application service for Repost Item Valuation tracking.
/// Per DO-NOT: "Skip advisory locking during SLE repost (causes data corruption under concurrency)"
/// Per DO-NOT: "Process repost item valuation outside configured timeslot"
/// </summary>
[Authorize(MyERPPermissions.StockEntries.Default)]
public class RepostItemValuationAppService : ApplicationService, IRepostItemValuationAppService
{
    private readonly IRepository<RepostItemValuation, Guid> _repository;

    public RepostItemValuationAppService(IRepository<RepostItemValuation, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<PagedResultDto<RepostItemValuationDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<RepostStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        var count = query.Count();
        var items = query.OrderByDescending(x => x.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<RepostItemValuationDto>(count, items.Select(ObjectMapper.Map<RepostItemValuation, RepostItemValuationDto>).ToList());
    }

    public async Task<RepostItemValuationDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return ObjectMapper.Map<RepostItemValuation, RepostItemValuationDto>(entity);
    }

    /// <summary>
    /// Creates a repost request. Checks for dedup (covered by existing queued/in-progress)
    /// and ensures posting date is after the company's latest period closing date (PR #58605).
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Create)]
    public async Task<RepostItemValuationDto> CreateAsync(CreateRepostItemValuationDto input)
    {
        var pcvRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.PeriodClosingVoucher, Guid>>();
        var pcvQuery = await pcvRepo.GetQueryableAsync();
        var maxPeriodClosing = pcvQuery
            .Where(p => p.CompanyId == input.CompanyId && p.Status == Core.DocumentStatus.Submitted)
            .OrderByDescending(p => p.PostingDate)
            .Select(p => (DateTime?)p.PostingDate)
            .FirstOrDefault();

        if (maxPeriodClosing.HasValue && input.PostingDate.Date <= maxPeriodClosing.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Due to period closing, you cannot repost item valuation on or before {maxPeriodClosing.Value:yyyy-MM-dd}.");
        }

        // Per ERPNext PR #72504: validate Company Accounts Frozen Till Date before queueing repost
        var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        if (companyRepo != null && input.CompanyId != Guid.Empty)
        {
            var company = await companyRepo.FindAsync(input.CompanyId);
            if (company != null)
            {
                DomainServices.StockRepostGuardService.ValidateAccountsFreezeForRepost(
                    input.PostingDate,
                    company.AccountsFrozenTillDate,
                    company.Name);
            }
        }

        if (input.WarehouseId.HasValue && input.WarehouseId.Value != Guid.Empty)
        {
            var whRepo = LazyServiceProvider.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var warehouse = await whRepo.FindAsync(input.WarehouseId.Value)
                    ?? (await whRepo.GetQueryableAsync()).FirstOrDefault(w => w.Id == input.WarehouseId.Value);
                if (warehouse != null)
                {
                    // Per ERPNext PR #65938: repost warehouse must belong to the company
                    if (input.CompanyId != Guid.Empty && warehouse.CompanyId != Guid.Empty && warehouse.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("warehouseCompany", warehouse.CompanyId)
                            .WithData("repostCompany", input.CompanyId);
                    }
                    // Per ERPNext PR #70547: group warehouses cannot be used on stock valuation reposts
                    if (warehouse.IsGroup)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
                    }
                }
            }
        }

        var entity = new RepostItemValuation(GuidGenerator.Create(), input.CompanyId,
            (RepostMethod)input.BasedOn, input.PostingDate, input.ItemId, input.WarehouseId,
            CurrentTenant.Id);
        entity.RepostGlEntries = input.RepostGlEntries;
        entity.RepostOnlyAccountingLedgers = input.RepostOnlyAccountingLedgers;
        entity.RecalculateValuationRate = input.RecalculateValuationRate;
        entity.VoucherType = input.VoucherType;
        entity.VoucherId = input.VoucherId;

        entity.ResetRepostOnlyAccountingLedgers();
        entity.ValidateRepostOnlyAccountingLedgers();

        // Validate voucher requirements (ERPNext PR #62287 / commit 712806f9ae, 81940327fe)
        bool? isUpdateStock = null;
        bool? isTransferStockEntry = null;
        if (entity.BasedOn == RepostMethod.Transaction && entity.VoucherId.HasValue)
        {
            if (string.Equals(entity.VoucherType, "Purchase Invoice", StringComparison.OrdinalIgnoreCase))
            {
                var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
                var pi = await piRepo.FindAsync(entity.VoucherId.Value);
                isUpdateStock = pi?.UpdateStock;
            }
            else if (string.Equals(entity.VoucherType, "Stock Entry", StringComparison.OrdinalIgnoreCase))
            {
                var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
                var se = await seRepo.FindAsync(entity.VoucherId.Value);
                if (se != null)
                {
                    isTransferStockEntry = se.HasTransferRow
                        || se.EntryType is StockEntryType.MaterialTransfer or StockEntryType.MaterialTransferForManufacture or StockEntryType.SendToSubcontractor;
                }
            }
        }

        entity.ValidateUpdateStock(isUpdateStock);
        entity.ValidateRecalculateValuationRate(isUpdateStock, isTransferStockEntry);

        // Check if covered by existing queued/in-progress repost
        var query = await _repository.GetQueryableAsync();
        var existingActive = query
            .Where(x => x.CompanyId == input.CompanyId
                        && (x.Status == RepostStatus.Queued || x.Status == RepostStatus.InProgress))
            .ToList();

        foreach (var existing in existingActive)
        {
            if (entity.IsCoveredBy(existing))
            {
                entity.MarkSkipped("Covered by existing repost: " + existing.Id);
                entity.IsDeduplicated = true;
                entity.DedupRepostId = existing.Id;
                break;
            }
        }

        await _repository.InsertAsync(entity);
        await LogDocumentActivityAsync(entity, "Created", string.Empty, entity.Status.ToString(), $"Created Repost Item Valuation ({entity.BasedOn}, {entity.PostingDate:yyyy-MM-dd})");
        return ObjectMapper.Map<RepostItemValuation, RepostItemValuationDto>(entity);
    }

    /// <summary>Get count of pending (queued) reposts for dashboard.</summary>
    public async Task<int> GetPendingCountAsync(Guid companyId)
    {
        var query = await _repository.GetQueryableAsync();
        return query.Count(x => x.CompanyId == companyId && x.Status == RepostStatus.Queued);
    }

    /// <summary>
    /// Restarts a failed, skipped, or cancelled repost operation (Gotcha #6004).
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Create)]
    public async Task<RepostItemValuationDto> RestartAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.Restart();

        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Restarted", fromStatus, entity.Status.ToString(), "Restarted Repost Item Valuation");
        return MapToDto(entity);
    }

    /// <summary>
    /// Cancels a queued, in-progress, or failed repost operation (Gotcha #6004).
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Create)]
    public async Task<RepostItemValuationDto> CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.Cancel();

        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Cancelled", fromStatus, entity.Status.ToString(), "Cancelled Repost Item Valuation");
        return MapToDto(entity);
    }

    private async Task LogDocumentActivityAsync(
        RepostItemValuation entity,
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
            "RepostItemValuation",
            entity.Id,
            action,
            entity.CompanyId,
            entity.Id.ToString(),
            fromStatus,
            toStatus,
            userId,
            description,
            tenantId));
    }

    /// <summary>
    /// Computes summary metrics for stock repost operations (Gotcha #6004).
    /// </summary>
    public async Task<RepostItemValuationSummaryDto> GetSummaryAsync(Guid companyId)
    {
        var query = await _repository.GetQueryableAsync();
        var companyReposts = query.Where(x => x.CompanyId == companyId).ToList();

        var lastProcessed = companyReposts
            .Where(x => x.Status == RepostStatus.Completed)
            .OrderByDescending(x => x.LastModificationTime ?? x.CreationTime)
            .Select(x => (DateTime?)(x.LastModificationTime ?? x.CreationTime))
            .FirstOrDefault();

        return new RepostItemValuationSummaryDto
        {
            CompanyId = companyId,
            QueuedCount = companyReposts.Count(x => x.Status == RepostStatus.Queued),
            InProgressCount = companyReposts.Count(x => x.Status == RepostStatus.InProgress),
            CompletedCount = companyReposts.Count(x => x.Status == RepostStatus.Completed),
            FailedCount = companyReposts.Count(x => x.Status == RepostStatus.Failed),
            SkippedCount = companyReposts.Count(x => x.Status == RepostStatus.Skipped),
            CancelledCount = companyReposts.Count(x => x.Status == RepostStatus.Cancelled),
            TotalEntriesProcessed = companyReposts.Sum(x => x.CurrentIndex),
            LastProcessedDate = lastProcessed
        };
    }

    private static RepostItemValuationDto MapToDto(RepostItemValuation entity)
    {
        return new RepostItemValuationDto
        {
            Id = entity.Id,
            CompanyId = entity.CompanyId,
            BasedOn = (int)entity.BasedOn,
            ItemId = entity.ItemId,
            WarehouseId = entity.WarehouseId,
            PostingDate = entity.PostingDate,
            Status = (int)entity.Status,
            RepostGlEntries = entity.RepostGlEntries,
            RepostOnlyAccountingLedgers = entity.RepostOnlyAccountingLedgers,
            TotalAffectedEntries = entity.TotalAffectedEntries,
            CurrentIndex = entity.CurrentIndex,
            ErrorLog = entity.ErrorLog,
            VoucherType = entity.VoucherType,
            VoucherId = entity.VoucherId,
            IsDeduplicated = entity.IsDeduplicated,
            CreationTime = entity.CreationTime
        };
    }
}
