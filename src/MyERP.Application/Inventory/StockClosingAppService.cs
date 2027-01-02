using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

/// <summary>
/// AppService for Stock Closing Entry — period-end stock balance snapshots.
/// Delegates to StockClosingService for incremental closing generation.
/// </summary>
[Authorize(MyERPPermissions.StockEntries.Default)]
public class StockClosingAppService : ApplicationService, IStockClosingAppService
{
    private readonly StockClosingService _closingService;
    private readonly IRepository<StockClosingEntry, Guid> _repository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Warehouse, Guid> _warehouseRepository;

    public StockClosingAppService(
        StockClosingService closingService,
        IRepository<StockClosingEntry, Guid> repository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Warehouse, Guid> warehouseRepository)
    {
        _closingService = closingService;
        _repository = repository;
        _itemRepository = itemRepository;
        _warehouseRepository = warehouseRepository;
    }

    public async Task<PagedResultDto<StockClosingEntryDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<StockClosingStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        var totalCount = query.Count();
        var items = query.OrderByDescending(c => c.ToDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<StockClosingEntryDto>(totalCount, items.Select(x => ObjectMapper.Map<StockClosingEntry, StockClosingEntryDto>(x)).ToList());
    }

    public async Task<StockClosingEntryDto> GetAsync(Guid id)
    {
        var query = await _repository.WithDetailsAsync(e => e.Balances);
        var entry = query.First(e => e.Id == id);
        var dto = ObjectMapper.Map<StockClosingEntry, StockClosingEntryDto>(entry);

        // Resolve item and warehouse names for balances
        if (entry.Balances.Any())
        {
            var itemIds = entry.Balances.Select(b => b.ItemId).Distinct().ToList();
            var warehouseIds = entry.Balances.Select(b => b.WarehouseId).Distinct().ToList();

            var itemQuery = await _itemRepository.GetQueryableAsync();
            var itemNames = itemQuery.Where(i => itemIds.Contains(i.Id))
                .Select(i => new { i.Id, i.ItemName }).ToList()
                .ToDictionary(i => i.Id, i => i.ItemName);

            var whQuery = await _warehouseRepository.GetQueryableAsync();
            var warehouseNames = whQuery.Where(w => warehouseIds.Contains(w.Id))
                .Select(w => new { w.Id, w.Name }).ToList()
                .ToDictionary(w => w.Id, w => w.Name);

            dto.Balances = entry.Balances.Select(b => new StockClosingBalanceDto
            {
                Id = b.Id,
                ItemId = b.ItemId,
                ItemName = itemNames.GetValueOrDefault(b.ItemId),
                WarehouseId = b.WarehouseId,
                WarehouseName = warehouseNames.GetValueOrDefault(b.WarehouseId),
                Qty = b.Qty,
                StockValue = b.StockValue,
                ValuationRate = b.ValuationRate,
            }).OrderBy(b => b.ItemName).ThenBy(b => b.WarehouseName).ToList();
        }

        return dto;
    }

    /// <summary>
    /// Generate a new stock closing entry for a company up to the specified date.
    /// Uses incremental logic (builds on previous closing + SLE delta).
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Create)]
    public async Task<StockClosingEntryDto> GenerateAsync(CreateStockClosingDto input)
    {
        if (input.CompanyId == Guid.Empty)
            throw new BusinessException(MyERPDomainErrorCodes.StockClosingCompanyRequired);

        var maxAllowedDate = MalaysiaTime.Today;
        if (input.ToDate.Date > maxAllowedDate)
            throw new BusinessException(MyERPDomainErrorCodes.StockClosingFutureDateNotAllowed);

        // Check no existing submitted closing covers this date
        var isCovered = await _closingService.IsDateCoveredByClosingAsync(input.CompanyId, input.ToDate);
        if (isCovered)
            throw new BusinessException(MyERPDomainErrorCodes.StockClosingDateAlreadyCovered)
                .WithData("toDate", input.ToDate.ToString("dd/MM/yyyy"));

        var closing = await _closingService.GenerateClosingAsync(
            input.CompanyId, input.ToDate, CurrentTenant.Id);
        await TryLogActivityAsync(closing, "Generated", "Draft", closing.Status.ToString(),
            $"Stock Closing generated up to {closing.ToDate:yyyy-MM-dd} ({closing.TotalEntries} balances)");
        return LazyServiceProvider != null
            ? ObjectMapper.Map<StockClosingEntry, StockClosingEntryDto>(closing)
            : new StockClosingEntryDto { Id = closing.Id, CompanyId = closing.CompanyId, ToDate = closing.ToDate, Status = (int)closing.Status };
    }

    /// <summary>
    /// Submit a draft stock closing entry, freezing the data.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Submit)]
    public async Task<StockClosingEntryDto> SubmitAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);

        // Re-check coverage at submit time in case another closing covering ToDate was submitted after this draft was generated
        var isCovered = await _closingService.IsDateCoveredByClosingAsync(entry.CompanyId, entry.ToDate);
        if (isCovered)
            throw new BusinessException(MyERPDomainErrorCodes.StockClosingDateAlreadyCovered)
                .WithData("toDate", entry.ToDate.ToString("dd/MM/yyyy"));

        var previousStatus = entry.Status.ToString();
        entry.Submit();
        await _repository.UpdateAsync(entry);
        await TryLogActivityAsync(entry, "Submitted", previousStatus, entry.Status.ToString(),
            $"Stock Closing submitted up to {entry.ToDate:yyyy-MM-dd}");
        return LazyServiceProvider != null
            ? ObjectMapper.Map<StockClosingEntry, StockClosingEntryDto>(entry)
            : new StockClosingEntryDto { Id = entry.Id, CompanyId = entry.CompanyId, ToDate = entry.ToDate, Status = (int)entry.Status };
    }

    /// <summary>
    /// Cancel a submitted stock closing entry, allowing reposting for covered dates.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Cancel)]
    public async Task<StockClosingEntryDto> CancelAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        var hasLater = await _closingService.HasLaterSubmittedClosingAsync(entry.CompanyId, entry.ToDate);
        if (hasLater)
            throw new BusinessException(MyERPDomainErrorCodes.StockClosingCannotCancelWithLaterClosing);

        var previousStatus = entry.Status.ToString();
        entry.Cancel();
        await _repository.UpdateAsync(entry);
        await TryLogActivityAsync(entry, "Cancelled", previousStatus, entry.Status.ToString(),
            $"Stock Closing cancelled for {entry.ToDate:yyyy-MM-dd}");
        return LazyServiceProvider != null
            ? ObjectMapper.Map<StockClosingEntry, StockClosingEntryDto>(entry)
            : new StockClosingEntryDto { Id = entry.Id, CompanyId = entry.CompanyId, ToDate = entry.ToDate, Status = (int)entry.Status };
    }

    /// <summary>
    /// Regenerate balances for a submitted stock closing entry.
    /// Per ERPNext PR #60127: blocked if a later closing entry exists.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Submit)]
    public async Task<StockClosingEntryDto> RegenerateAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        if (entry.Status != StockClosingStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.StockClosingMustBeSubmittedToGenerate);

        var hasLater = await _closingService.HasLaterSubmittedClosingAsync(entry.CompanyId, entry.ToDate);
        if (hasLater)
            throw new BusinessException(MyERPDomainErrorCodes.StockClosingCannotRegenerateWithLaterClosing);

        var updated = await _closingService.RegenerateClosingAsync(id);
        await TryLogActivityAsync(updated, "Regenerated", updated.Status.ToString(), updated.Status.ToString(),
            $"Stock Closing balances regenerated up to {updated.ToDate:yyyy-MM-dd} ({updated.TotalEntries} balances)");
        return LazyServiceProvider != null
            ? ObjectMapper.Map<StockClosingEntry, StockClosingEntryDto>(updated)
            : new StockClosingEntryDto { Id = updated.Id, CompanyId = updated.CompanyId, ToDate = updated.ToDate, Status = (int)updated.Status };
    }

    private async Task TryLogActivityAsync(
        StockClosingEntry entry,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "StockClosingEntry", entry.Id,
            action, entry.CompanyId,
            $"SC-{entry.ToDate:yyyyMMdd}", fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }
}
