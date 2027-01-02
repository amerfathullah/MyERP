using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Permissions;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Assets;

[Authorize(MyERPPermissions.AssetRepairs.Default)]
public class AssetRepairAppService : ApplicationService, IAssetRepairAppService
{
    private readonly IRepository<AssetRepair, Guid> _repository;
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AssetActivity, Guid> _activityRepository;
    private readonly IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid> _purchaseInvoiceRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<Account, Guid>? _accountRepository;
    private readonly IRepository<MyERP.Inventory.Entities.Item, Guid>? _itemRepository;
    private readonly AssetRepairMapper _mapper;
    private readonly AssetLifecycleManager _lifecycleManager;

    public AssetRepairAppService(
        IRepository<AssetRepair, Guid> repository,
        IRepository<Asset, Guid> assetRepository,
        IRepository<AssetActivity, Guid> activityRepository,
        IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid> purchaseInvoiceRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        AssetRepairMapper mapper,
        AssetLifecycleManager lifecycleManager,
        IRepository<Account, Guid>? accountRepository = null,
        IRepository<MyERP.Inventory.Entities.Item, Guid>? itemRepository = null)
    {
        _repository = repository;
        _assetRepository = assetRepository;
        _activityRepository = activityRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _journalEntryRepository = journalEntryRepository;
        _mapper = mapper;
        _lifecycleManager = lifecycleManager;
        _accountRepository = accountRepository;
        _itemRepository = itemRepository;
    }

    /// <summary>
    /// Per ERPNext asset_repair.py validate_purchase_invoice_status: every referenced Purchase
    /// Invoice must actually be submitted, and belong to the same company as the repair — neither
    /// was checked here, so an Asset Repair could capitalize a cost claimed against a Draft/
    /// Cancelled invoice, or one from an unrelated company, straight onto the asset's book value.
    /// </summary>
    private async Task ValidateInvoiceRowsAsync(CreateUpdateAssetRepairDto input)
    {
        if (input.Invoices == null || !input.Invoices.Any()) return;

        var invoiceIds = input.Invoices.Select(i => i.PurchaseInvoiceId).Distinct().ToArray();
        var invoices = (await _purchaseInvoiceRepository.GetQueryableAsync())
            .Where(pi => invoiceIds.Contains(pi.Id))
            .ToDictionary(pi => pi.Id);

        foreach (var invoiceId in invoiceIds)
        {
            if (!invoices.TryGetValue(invoiceId, out var pi))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Purchase Invoice {invoiceId} does not exist.");
            }
            if (pi.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Purchase Invoice {pi.InvoiceNumber} belongs to a different company.");
            }
            // MyERP splits ERPNext's atomic "submit" into Submit (status change) + Post (GL creation)
            // steps, so a fully processed invoice ends at Posted, not Submitted. Accepting only
            // Submitted would reject exactly the invoices whose GL actually exists to claim against.
            if (pi.Status != Core.DocumentStatus.Submitted && pi.Status != Core.DocumentStatus.Posted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Purchase Invoice {pi.InvoiceNumber} must be submitted.");
            }
        }
    }

    /// <summary>
    /// Per ERPNext asset_repair.py validate_purchase_invoice_repair_cost / get_unallocated_repair_cost:
    /// the repair cost claimed against a given (Purchase Invoice, Expense Account) pair must not exceed
    /// what was actually posted to GL for that pair, minus whatever other completed Asset Repair
    /// documents have already claimed against the same pair. Without this, two separate Asset Repair
    /// documents could each capitalize the full invoice expense onto their own asset's book value,
    /// double- (or N-times-) counting the same underlying Purchase Invoice cost. "Completed" is
    /// MyERP's equivalent of ERPNext's submitted (docstatus=1) state — Pending repairs, like ERPNext
    /// drafts, don't count as allocated yet, so re-running this check in CompleteAsync (the "submit"
    /// moment) is what actually resolves a race between two still-Pending documents claiming the
    /// same pair: whichever completes first locks in its allocation.
    /// </summary>
    private async Task ValidateRepairCostAllocationAsync(
        Guid? excludeRepairId,
        IEnumerable<(Guid PurchaseInvoiceId, Guid ExpenseAccountId, decimal RepairCost)> rows)
    {
        var claims = rows.Where(r => r.RepairCost > 0).ToList();
        if (claims.Count == 0) return;

        var invoiceIds = claims.Select(c => c.PurchaseInvoiceId).Distinct().ToArray();

        // Per ERPNext PR #71736 (get_total_expense_amount): net posted Debit Notes / Returns
        // against the original Purchase Invoice so returned expense is not available for repair allocation.
        var debitNotesByOriginal = new Dictionary<Guid, List<Guid>>();
        var piQuery = await _purchaseInvoiceRepository.GetQueryableAsync();
        if (piQuery != null)
        {
            var postedDebitNotes = piQuery
                .Where(p => p.ReturnAgainstId.HasValue
                    && invoiceIds.Contains(p.ReturnAgainstId.Value)
                    && (p.Status == Core.DocumentStatus.Submitted || p.Status == Core.DocumentStatus.Posted))
                .Select(p => new { p.Id, OriginalId = p.ReturnAgainstId!.Value })
                .ToList();
            foreach (var dn in postedDebitNotes)
            {
                if (!debitNotesByOriginal.TryGetValue(dn.OriginalId, out var list))
                {
                    list = new List<Guid>();
                    debitNotesByOriginal[dn.OriginalId] = list;
                }
                list.Add(dn.Id);
            }
        }

        var allVoucherIds = invoiceIds
            .Concat(debitNotesByOriginal.Values.SelectMany(v => v))
            .Distinct()
            .ToArray();

        var jeQuery = await _journalEntryRepository.GetQueryableAsync();
        var journals = jeQuery
            .Where(je => je.ReferenceType == "PurchaseInvoice" && je.ReferenceId.HasValue && allVoucherIds.Contains(je.ReferenceId.Value))
            .Where(je => je.Status == Core.DocumentStatus.Posted)
            .ToList();

        var repairQuery = await _repository.WithDetailsAsync(r => r.Invoices);
        var otherCompletedRepairs = repairQuery
            .Where(r => r.Status == AssetRepairStatus.Completed && r.Id != excludeRepairId)
            .ToList();

        foreach (var claim in claims)
        {
            var relatedIds = new HashSet<Guid> { claim.PurchaseInvoiceId };
            if (debitNotesByOriginal.TryGetValue(claim.PurchaseInvoiceId, out var dnIds))
            {
                foreach (var dnId in dnIds) relatedIds.Add(dnId);
            }

            var glTotal = journals
                .Where(je => je.ReferenceId.HasValue && relatedIds.Contains(je.ReferenceId.Value))
                .SelectMany(je => je.Lines)
                .Where(l => l.AccountId == claim.ExpenseAccountId)
                .Sum(l => l.IsDebit ? l.Amount : -l.Amount);

            var allocatedByOthers = otherCompletedRepairs
                .SelectMany(r => r.Invoices)
                .Where(i => i.PurchaseInvoiceId == claim.PurchaseInvoiceId && i.ExpenseAccountId == claim.ExpenseAccountId)
                .Sum(i => i.RepairCost);

            var unallocated = Math.Round(glTotal - allocatedByOthers, 2);
            var claimedCost = Math.Round(claim.RepairCost, 2);

            if (claimedCost > unallocated)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail",
                        $"Claimed repair cost ({claim.RepairCost:N2}) exceeds the unallocated posted expense " +
                        $"({unallocated:N2}) for this Purchase Invoice and Expense Account.");
            }
        }
    }

    public async Task<PagedResultDto<AssetRepairDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.WithDetailsAsync(r => r.StockItems, r => r.Invoices);

        if (input.CompanyId.HasValue)
            query = query.Where(r => r.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<AssetRepairStatus>(input.Status, ignoreCase: true, out var status))
            query = query.Where(r => r.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(r => r.FailureDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(r => r.FailureDate < input.ToDate.Value.Date.AddDays(1));

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var term = input.Filter.Trim().ToLower();
            var matchingAssetIds = (await _assetRepository.GetQueryableAsync())
                .Where(a => a.AssetName.ToLower().Contains(term) || a.AssetNumber.ToLower().Contains(term))
                .Select(a => a.Id)
                .ToList();
            query = query.Where(r =>
                (r.RepairDescription != null && r.RepairDescription.ToLower().Contains(term))
                || matchingAssetIds.Contains(r.AssetId));
        }

        var totalCount = await AsyncExecuter.CountAsync(query);
        var items = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(r => r.CreationTime)
                .Skip(input.SkipCount)
                .Take(input.MaxResultCount));

        return new PagedResultDto<AssetRepairDto>(totalCount, items.Select(_mapper.Map).ToList());
    }

    public async Task<AssetRepairDto> GetAsync(Guid id)
    {
        var query = await _repository.WithDetailsAsync(r => r.StockItems, r => r.Invoices);
        var repair = await AsyncExecuter.FirstOrDefaultAsync(query, r => r.Id == id);

        if (repair == null)
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);

        return _mapper.Map(repair);
    }

    [Authorize(MyERPPermissions.AssetRepairs.Create)]
    public async Task<AssetRepairDto> CreateAsync(CreateUpdateAssetRepairDto input)
    {
        var asset = await _assetRepository.GetAsync(input.AssetId);

        if (asset.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCompanyMismatch)
                .WithData("assetName", asset.AssetName);
        }

        // Disallow repair on fully depreciated, sold, scrapped, capitalized, cancelled, or draft assets (ERPNext PR #51753 & #70525)
        if (asset.Status is AssetStatus.FullyDepreciated or AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized or AssetStatus.Cancelled or AssetStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCannotBeMoved)
                .WithData("assetName", asset.AssetName)
                .WithData("status", asset.Status.ToString());
        }

        // Validate completion date not before failure date
        if (input.CompletionDate.HasValue && input.CompletionDate.Value < input.FailureDate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        // Validate stock items are active and well-formed
        if (input.StockItems != null && input.StockItems.Any())
        {
            ValidateStockItems(input.StockItems);
            var itemValidation = LazyServiceProvider.LazyGetRequiredService<ItemTransactionValidationService>();
            await itemValidation.ValidateItemsForTransactionAsync(input.StockItems.Select(i => i.ItemId).ToArray());
            await ValidateStockItemWarehousesAsync(input.CompanyId, input.StockItems.Select(i => i.WarehouseId));
        }

        // Validate non-negative repair cost (ERPNext PR #49190 / commit c140596ab3)
        if (input.RepairCost < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "RepairCost");
        }

        // Per ERPNext validate_purchase_invoice_status: every referenced invoice must be submitted
        // and belong to this company.
        await ValidateInvoiceRowsAsync(input);
        await ValidateCostCenterAsync(input.CompanyId, input.CostCenterId);
        await ValidateProjectCompanyAsync(input.CompanyId, input.ProjectId);

        // Validate duplicate purchase invoice rows (per ERPNext PR #50804 / commit ff9b392024)
        if (input.Invoices != null && input.Invoices.Any())
        {
            if (input.Invoices.Any(i => i.RepairCost < 0))
            {
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "RepairCost");
            }

            var duplicates = input.Invoices
                .GroupBy(i => (i.PurchaseInvoiceId, i.ExpenseAccountId))
                .Where(g => g.Count() > 1)
                .ToList();

            if (duplicates.Any())
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Duplicate Purchase Invoice and Expense Account combination found in Asset Repair invoice rows.");
            }

            // Per ERPNext validate_purchase_invoice_repair_cost: claimed cost per (invoice, expense
            // account) pair cannot exceed what's unallocated against that pair's posted GL amount.
            await ValidateRepairCostAllocationAsync(
                excludeRepairId: null,
                input.Invoices
                    .Where(i => i.ExpenseAccountId.HasValue)
                    .Select(i => (i.PurchaseInvoiceId, i.ExpenseAccountId!.Value, i.RepairCost)));
        }

        var repairNumber = $"AS-REP-{MalaysiaTime.Now:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";
        var repair = new AssetRepair(
            GuidGenerator.Create(),
            repairNumber,
            input.CompanyId,
            input.AssetId,
            CurrentTenant.Id)
        {
            RepairDescription = input.RepairDescription,
            ActionsPerformed = input.ActionsPerformed,
            Downtime = input.Downtime,
            FailureDate = input.FailureDate,
            CompletionDate = input.CompletionDate,
            CostCenterId = input.CostCenterId,
            ProjectId = input.ProjectId,
            RepairCost = input.RepairCost,
            CapitalizeRepairCost = input.CapitalizeRepairCost,
            IncreaseInAssetLife = input.IncreaseInAssetLife,
        };

        if (input.StockItems != null)
        {
            foreach (var stockItem in input.StockItems)
            {
                repair.AddStockItem(
                    GuidGenerator.Create(),
                    stockItem.ItemId,
                    stockItem.Qty,
                    stockItem.ValuationRate,
                    stockItem.WarehouseId,
                    stockItem.ItemName,
                    stockItem.SerialAndBatchBundleId);
            }
        }

        if (input.Invoices != null)
        {
            foreach (var inv in input.Invoices)
            {
                repair.AddInvoice(
                    GuidGenerator.Create(),
                    inv.PurchaseInvoiceId,
                    inv.RepairCost,
                    inv.PurchaseInvoiceNumber,
                    inv.ExpenseAccountId);
            }
        }

        // Per gotcha #35: fully depreciated assets can be repaired
        // but capitalize_repair_cost and increase_in_asset_life are forced to 0
        repair.ApplyFullyDepreciatedRules(!_lifecycleManager.GetRepairOptions(asset).CanCapitalize);

        repair.CalculateTotals();
        repair.SetDowntime();

        await _repository.InsertAsync(repair);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            asset.Id,
            AssetActivityType.Repaired,
            $"Asset out of order due to Asset Repair {repair.RepairNumber}",
            repair.FailureDate ?? MalaysiaTime.Now,
            repair.RepairDescription,
            "AssetRepair",
            repair.Id.ToString(),
            CurrentTenant.Id);
        await _activityRepository.InsertAsync(activity);
        await LogDocumentActivityAsync(repair, "Created", string.Empty, repair.Status.ToString(), $"Created Asset Repair {repair.RepairNumber}");

        return _mapper.Map(repair);
    }

    [Authorize(MyERPPermissions.AssetRepairs.Edit)]
    public async Task<AssetRepairDto> UpdateAsync(Guid id, CreateUpdateAssetRepairDto input)
    {
        var query = await _repository.WithDetailsAsync(r => r.StockItems, r => r.Invoices);
        var repair = await AsyncExecuter.FirstOrDefaultAsync(query, r => r.Id == id);

        if (repair == null)
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);

        if (repair.Status != AssetRepairStatus.Pending)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var asset = await _assetRepository.GetAsync(input.AssetId);

        if (asset.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCompanyMismatch)
                .WithData("assetName", asset.AssetName);
        }

        // Disallow repair on fully depreciated, sold, scrapped, capitalized, cancelled, or draft assets (ERPNext PR #51753 & #70525)
        if (asset.Status is AssetStatus.FullyDepreciated or AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized or AssetStatus.Cancelled or AssetStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCannotBeMoved)
                .WithData("assetName", asset.AssetName)
                .WithData("status", asset.Status.ToString());
        }

        if (input.CompletionDate.HasValue && input.CompletionDate.Value < input.FailureDate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        if (input.StockItems != null && input.StockItems.Any())
        {
            ValidateStockItems(input.StockItems);
            var itemValidation = LazyServiceProvider.LazyGetRequiredService<ItemTransactionValidationService>();
            await itemValidation.ValidateItemsForTransactionAsync(input.StockItems.Select(i => i.ItemId).ToArray());
            await ValidateStockItemWarehousesAsync(repair.CompanyId, input.StockItems.Select(i => i.WarehouseId));
        }

        // Validate non-negative repair cost (ERPNext PR #49190 / commit c140596ab3)
        if (input.RepairCost < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "RepairCost");
        }

        // Per ERPNext validate_purchase_invoice_status: every referenced invoice must be submitted
        // and belong to this company.
        await ValidateInvoiceRowsAsync(input);
        await ValidateCostCenterAsync(input.CompanyId, input.CostCenterId);
        await ValidateProjectCompanyAsync(input.CompanyId, input.ProjectId);

        // Validate duplicate purchase invoice rows (per ERPNext PR #50804 / commit ff9b392024)
        if (input.Invoices != null && input.Invoices.Any())
        {
            if (input.Invoices.Any(i => i.RepairCost < 0))
            {
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "RepairCost");
            }

            var duplicates = input.Invoices
                .GroupBy(i => (i.PurchaseInvoiceId, i.ExpenseAccountId))
                .Where(g => g.Count() > 1)
                .ToList();

            if (duplicates.Any())
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Duplicate Purchase Invoice and Expense Account combination found in Asset Repair invoice rows.");
            }

            // Per ERPNext validate_purchase_invoice_repair_cost: claimed cost per (invoice, expense
            // account) pair cannot exceed what's unallocated against that pair's posted GL amount.
            await ValidateRepairCostAllocationAsync(
                excludeRepairId: repair.Id,
                input.Invoices
                    .Where(i => i.ExpenseAccountId.HasValue)
                    .Select(i => (i.PurchaseInvoiceId, i.ExpenseAccountId!.Value, i.RepairCost)));
        }

        repair.AssetId = input.AssetId;
        repair.RepairDescription = input.RepairDescription;
        repair.ActionsPerformed = input.ActionsPerformed;
        repair.Downtime = input.Downtime;
        repair.FailureDate = input.FailureDate;
        repair.CompletionDate = input.CompletionDate;
        repair.CostCenterId = input.CostCenterId;
        repair.ProjectId = input.ProjectId;
        repair.RepairCost = input.RepairCost;
        repair.CapitalizeRepairCost = input.CapitalizeRepairCost;
        repair.IncreaseInAssetLife = input.IncreaseInAssetLife;

        repair.StockItems.Clear();
        if (input.StockItems != null)
        {
            foreach (var stockItem in input.StockItems)
            {
                repair.AddStockItem(
                    stockItem.Id ?? GuidGenerator.Create(),
                    stockItem.ItemId,
                    stockItem.Qty,
                    stockItem.ValuationRate,
                    stockItem.WarehouseId,
                    stockItem.ItemName,
                    stockItem.SerialAndBatchBundleId);
            }
        }

        repair.Invoices.Clear();
        if (input.Invoices != null)
        {
            foreach (var inv in input.Invoices)
            {
                repair.AddInvoice(
                    inv.Id ?? GuidGenerator.Create(),
                    inv.PurchaseInvoiceId,
                    inv.RepairCost,
                    inv.PurchaseInvoiceNumber,
                    inv.ExpenseAccountId);
            }
        }

        repair.ApplyFullyDepreciatedRules(!_lifecycleManager.GetRepairOptions(asset).CanCapitalize);

        repair.CalculateTotals();
        repair.SetDowntime();

        await _repository.UpdateAsync(repair);
        return _mapper.Map(repair);
    }

    [Authorize(MyERPPermissions.AssetRepairs.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var repair = await _repository.GetAsync(id);
        if (repair.Status != AssetRepairStatus.Pending)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            repair.AssetId,
            AssetActivityType.Repaired,
            $"Asset Repair {repair.RepairNumber} deleted",
            DateTime.UtcNow,
            repair.RepairDescription,
            "AssetRepair",
            repair.Id.ToString(),
            CurrentTenant.Id);
        await _activityRepository.InsertAsync(activity);

        await _repository.DeleteAsync(id);
    }

    private static void ValidateStockItems(IEnumerable<CreateUpdateAssetRepairConsumedItemDto> stockItems)
    {
        foreach (var item in stockItems)
        {
            if (item.ItemId == Guid.Empty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Item is required for consumed stock items.");
            }
            if (!item.WarehouseId.HasValue || item.WarehouseId.Value == Guid.Empty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Warehouse is required for consumed stock item '{item.ItemName ?? item.ItemId.ToString()}'.");
            }
            if (item.Qty <= 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "Qty");
            }
            if (item.ValuationRate < 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "ValuationRate");
            }
        }
    }

    private async Task ValidateStockItemWarehousesAsync(Guid companyId, IEnumerable<Guid?> rawWarehouseIds)
    {
        var warehouseIds = rawWarehouseIds
            .Where(w => w.HasValue && w.Value != Guid.Empty)
            .Select(w => w!.Value)
            .Distinct()
            .ToList();
        if (warehouseIds.Count == 0) return;

        var whRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
        if (whRepo == null) return;

        foreach (var warehouseId in warehouseIds)
        {
            var warehouse = await whRepo.FindAsync(warehouseId)
                ?? (await whRepo.GetQueryableAsync()).FirstOrDefault(w => w.Id == warehouseId);
            if (warehouse == null) continue;

            // Per ERPNext PR #65938: repair stock item warehouse must belong to the repair's company
            if (companyId != Guid.Empty && warehouse.CompanyId != Guid.Empty && warehouse.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", warehouse.CompanyId)
                    .WithData("repairCompany", companyId);
            }

            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            if (warehouse.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
            }
        }
    }

    [Authorize(MyERPPermissions.AssetRepairs.Edit)]
    public async Task<AssetRepairDto> CompleteAsync(Guid id)
    {
        var query = await _repository.WithDetailsAsync(r => r.StockItems, r => r.Invoices);
        var repair = await AsyncExecuter.FirstOrDefaultAsync(query, r => r.Id == id);

        if (repair == null)
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);

        var completePostingDate = repair.CompletionDate ?? repair.FailureDate ?? MalaysiaTime.Today;
        var completeOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (completeOrchestrator != null)
        {
            await completeOrchestrator.ValidatePostingPeriodAsync(repair.CompanyId, completePostingDate, "AssetRepair");
        }

        repair.Complete();

        // Re-check the GL allocation cap at completion (ERPNext re-runs validate() on submit): two
        // Asset Repairs can both be Pending and pass the create/update check against the same
        // (invoice, account) pair since neither counts as "allocated" yet — whichever completes
        // first here locks in its claim, and the second is blocked.
        if (repair.Invoices.Any())
        {
            await ValidateRepairCostAllocationAsync(
                excludeRepairId: repair.Id,
                repair.Invoices
                    .Where(i => i.ExpenseAccountId.HasValue)
                    .Select(i => (i.PurchaseInvoiceId, i.ExpenseAccountId!.Value, i.RepairCost)));
        }

        var consumedStockLines = new List<(Guid ItemId, Guid WarehouseId, string ItemName, decimal ConsumedValue)>();
        if (repair.StockItems.Any())
        {
            var valuationService = LazyServiceProvider?.LazyGetService<StockValuationService>();
            var binService = LazyServiceProvider?.LazyGetService<BinService>();
            var postingDate = repair.CompletionDate ?? MalaysiaTime.Now;

            foreach (var stockItem in repair.StockItems)
            {
                if (!stockItem.WarehouseId.HasValue || stockItem.WarehouseId.Value == Guid.Empty)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Warehouse is required for consumed stock item '{stockItem.ItemName ?? stockItem.ItemId.ToString()}'.");
                }
                if (stockItem.Qty <= 0m)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                        .WithData("field", "Qty");
                }

                if (valuationService != null)
                {
                    Guid? bundleId = Guid.TryParse(stockItem.SerialAndBatchBundleId, out var parsedBundle)
                        ? parsedBundle
                        : null;

                    // Per ERPNext asset_repair.py decrease_stock_quantity + set_consumed_items_cost_from_stock_entry:
                    // issue stock at CompletionDate and overwrite row ValuationRate with actual ledger outgoing cost.
                    var sle = await valuationService.CreateLedgerEntryAsync(
                        repair.CompanyId,
                        stockItem.ItemId,
                        stockItem.WarehouseId.Value,
                        postingDate,
                        -stockItem.Qty,
                        incomingRate: 0m,
                        voucherType: "AssetRepair",
                        voucherId: repair.Id,
                        tenantId: repair.TenantId,
                        serialAndBatchBundleId: bundleId,
                        projectId: repair.ProjectId,
                        voucherDetailNo: stockItem.Id);

                    if (binService != null)
                    {
                        await binService.ApplyStockMovementAsync(
                            stockItem.ItemId,
                            stockItem.WarehouseId.Value,
                            -stockItem.Qty,
                            sle.StockValueDifference,
                            repair.TenantId);
                    }

                    var consumedValue = Math.Round(Math.Abs(sle.StockValueDifference), 2);
                    if (consumedValue <= 0m && sle.ValuationRate > 0m)
                    {
                        consumedValue = Math.Round(stockItem.Qty * sle.ValuationRate, 2);
                    }

                    stockItem.ValuationRate = stockItem.Qty > 0m
                        ? Math.Round(consumedValue / stockItem.Qty, 4)
                        : sle.ValuationRate;

                    consumedStockLines.Add((
                        stockItem.ItemId,
                        stockItem.WarehouseId.Value,
                        stockItem.ItemName ?? stockItem.ItemId.ToString(),
                        consumedValue));
                }
            }

            repair.CalculateTotals();
        }

        // Consumed stock cost is always added to asset value; repair cost is added if capitalized (ERPNext PR #47233 / commit ed8a8532e1)
        var capitalizedCost = repair.ConsumedItemsCost + (repair.CapitalizeRepairCost ? repair.RepairCost : 0m);
        if (capitalizedCost > 0)
        {
            var asset = await GetAssetWithDepreciationAsync(repair.AssetId);
            asset.ApplyRepairCapitalization(capitalizedCost, repair.CapitalizeRepairCost ? repair.IncreaseInAssetLife : 0);
            await _assetRepository.UpdateAsync(asset);

            await TryPostCapitalizationGlAsync(repair, asset, consumedStockLines);
        }

        // Per ERPNext PR #60020 (commit 862a5e921c): always log AssetActivity when repair is completed
        var completeActivity = new AssetActivity(
            GuidGenerator.Create(),
            repair.AssetId,
            AssetActivityType.Repaired,
            $"Asset Repair {repair.RepairNumber} marked as Completed",
            repair.CompletionDate ?? MalaysiaTime.Now,
            capitalizedCost > 0
                ? $"Capitalized amount: {capitalizedCost:N2}, Life extension: {(repair.CapitalizeRepairCost ? repair.IncreaseInAssetLife : 0)} months"
                : repair.ActionsPerformed,
            "AssetRepair",
            repair.Id.ToString(),
            CurrentTenant.Id);
        await _activityRepository.InsertAsync(completeActivity);

        await _repository.UpdateAsync(repair);
        await LogDocumentActivityAsync(repair, "Completed", "Pending", repair.Status.ToString(), $"Completed Asset Repair {repair.RepairNumber}");
        return _mapper.Map(repair);
    }

    [Authorize(MyERPPermissions.AssetRepairs.Edit)]
    public async Task<AssetRepairDto> CancelAsync(Guid id)
    {
        var query = await _repository.WithDetailsAsync(r => r.StockItems, r => r.Invoices);
        var repair = await AsyncExecuter.FirstOrDefaultAsync(query, r => r.Id == id);

        if (repair == null)
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);

        var wasCompleted = repair.Status == AssetRepairStatus.Completed;
        var cancelPostingDate = repair.CompletionDate ?? repair.FailureDate ?? MalaysiaTime.Today;
        var postingOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();

        if (wasCompleted)
        {
            var assetForGuard = await _assetRepository.FindAsync(repair.AssetId);
            if (assetForGuard != null && assetForGuard.Status is AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("detail", $"Cannot cancel completed repair for disposed asset '{assetForGuard.AssetName}' (status: {assetForGuard.Status}).");
            }

            if (postingOrchestrator != null)
            {
                await postingOrchestrator.ValidatePostingPeriodAsync(repair.CompanyId, cancelPostingDate, "AssetRepair");
            }
        }

        repair.Cancel();

        var capitalizedCost = wasCompleted
            ? repair.ConsumedItemsCost + (repair.CapitalizeRepairCost ? repair.RepairCost : 0m)
            : 0m;

        if (wasCompleted)
        {
            // Reverse consumed stock items with compensating inward SLE + Bin updates at repair posting date
            if (repair.StockItems.Any())
            {
                var valuationService = LazyServiceProvider?.LazyGetService<StockValuationService>();
                var binService = LazyServiceProvider?.LazyGetService<BinService>();
                if (valuationService != null)
                {
                    foreach (var stockItem in repair.StockItems)
                    {
                        if (!stockItem.WarehouseId.HasValue || stockItem.WarehouseId.Value == Guid.Empty || stockItem.Qty <= 0m)
                            continue;

                        var sle = await valuationService.CreateLedgerEntryAsync(
                            repair.CompanyId,
                            stockItem.ItemId,
                            stockItem.WarehouseId.Value,
                            cancelPostingDate,
                            stockItem.Qty,
                            incomingRate: stockItem.ValuationRate,
                            voucherType: "AssetRepair",
                            voucherId: repair.Id,
                            tenantId: repair.TenantId,
                            projectId: repair.ProjectId,
                            voucherDetailNo: stockItem.Id);

                        if (binService != null)
                        {
                            await binService.ApplyStockMovementAsync(
                                stockItem.ItemId,
                                stockItem.WarehouseId.Value,
                                stockItem.Qty,
                                sle.StockValueDifference,
                                repair.TenantId);
                        }
                    }
                }
            }

            // Reverse posted capitalization GL if any was created for this repair
            if (postingOrchestrator != null)
            {
                var postedJeIds = (await _journalEntryRepository.GetQueryableAsync())
                    .Where(je => je.ReferenceType == "AssetRepair"
                        && je.ReferenceId == repair.Id
                        && je.Status == Core.DocumentStatus.Posted)
                    .Select(je => je.Id)
                    .ToList();

                foreach (var jeId in postedJeIds)
                {
                    await postingOrchestrator.ReverseGlForJournalEntryAsync(jeId);
                }
            }

            if (capitalizedCost > 0)
            {
                var asset = await GetAssetWithDepreciationAsync(repair.AssetId);
                asset.ApplyRepairCapitalization(-1 * capitalizedCost, repair.CapitalizeRepairCost ? -1 * repair.IncreaseInAssetLife : 0);
                await _assetRepository.UpdateAsync(asset);
            }
        }

        // Per ERPNext PR #60020 (commit 862a5e921c): always log AssetActivity when repair is cancelled
        var cancelActivity = new AssetActivity(
            GuidGenerator.Create(),
            repair.AssetId,
            AssetActivityType.Repaired,
            $"Asset Repair {repair.RepairNumber} marked as Cancelled",
            DateTime.UtcNow,
            capitalizedCost > 0 ? $"Reverted capitalized repair cost of {capitalizedCost:N2}" : null,
            "AssetRepair",
            repair.Id.ToString(),
            CurrentTenant.Id);
        await _activityRepository.InsertAsync(cancelActivity);

        await _repository.UpdateAsync(repair);
        await LogDocumentActivityAsync(repair, "Cancelled", wasCompleted ? "Completed" : "Pending", repair.Status.ToString(), $"Cancelled Asset Repair {repair.RepairNumber}");
        return _mapper.Map(repair);
    }

    private async Task LogDocumentActivityAsync(
        AssetRepair repair,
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
            "AssetRepair",
            repair.Id,
            action,
            repair.CompanyId,
            repair.RepairNumber,
            fromStatus,
            toStatus,
            userId,
            description,
            tenantId));
    }

    private async Task<Asset> GetAssetWithDepreciationAsync(Guid assetId)
    {
        var query = await _assetRepository.WithDetailsAsync(a => a.DepreciationDetails, a => a.DepreciationSchedule);
        Asset? asset = null;
        if (query != null)
        {
            asset = LazyServiceProvider != null
                ? await AsyncExecuter.FirstOrDefaultAsync(query, a => a.Id == assetId)
                : query.FirstOrDefault(a => a.Id == assetId);
        }
        return asset ?? await _assetRepository.GetAsync(assetId);
    }

    /// <summary>
    /// Posts balanced GL for a completed Asset Repair when the asset's category accounts and an open
    /// fiscal year are configured: DR Fixed Asset account, CR stock accounts for consumed items,
    /// CR expense accounts for capitalized repair cost (per ERPNext AssetRepairGLComposer).
    /// </summary>
    private async Task TryPostCapitalizationGlAsync(
        AssetRepair repair,
        Asset asset,
        List<(Guid ItemId, Guid WarehouseId, string ItemName, decimal ConsumedValue)> consumedStockLines)
    {
        if (!asset.AssetCategoryId.HasValue) return;

        var categoryRepo = LazyServiceProvider?.LazyGetService<IRepository<AssetCategory, Guid>>();
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Company, Guid>>();
        var fiscalYearRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        var warehouseAccountService = LazyServiceProvider?.LazyGetService<WarehouseAccountService>();
        var numberGenerator = LazyServiceProvider?.LazyGetService<IDocumentNumberGenerator>();
        if (categoryRepo == null || companyRepo == null || fiscalYearRepo == null || numberGenerator == null)
            return;

        var category = (await categoryRepo.WithDetailsAsync(c => c.Accounts))
            .FirstOrDefault(c => c.Id == asset.AssetCategoryId.Value);
        var categoryAccounts = category?.GetAccountForCompany(repair.CompanyId);
        if (categoryAccounts == null) return;

        var postingDate = repair.CompletionDate ?? MalaysiaTime.Now;
        var postingDay = postingDate.Date;
        var fiscalYear = (await fiscalYearRepo.GetQueryableAsync())
            .Where(fy => fy.CompanyId == repair.CompanyId && !fy.IsClosed)
            .ToList()
            .FirstOrDefault(fy => fy.StartDate.Date <= postingDay && fy.EndDate.Date >= postingDay);
        if (fiscalYear == null) return;

        var company = await companyRepo.FindAsync(repair.CompanyId);
        var creditLines = new List<(Guid AccountId, decimal Amount, string Description)>();

        foreach (var line in consumedStockLines)
        {
            var amount = Math.Round(line.ConsumedValue, 2);
            if (amount <= 0m) continue;
            if (warehouseAccountService == null) return;

            var stockAccountId = await warehouseAccountService.ResolveStockAccountAsync(
                line.WarehouseId, repair.CompanyId, line.ItemId);
            creditLines.Add((stockAccountId, amount, $"Asset repair ({repair.RepairNumber}) — stock consumed: {line.ItemName}"));
        }

        if (repair.CapitalizeRepairCost && repair.RepairCost > 0m)
        {
            if (repair.Invoices.Any())
            {
                foreach (var inv in repair.Invoices)
                {
                    var amount = Math.Round(inv.RepairCost, 2);
                    if (amount <= 0m) continue;
                    var expAcctId = inv.ExpenseAccountId ?? company?.DefaultExpenseAccountId;
                    if (!expAcctId.HasValue) return;
                    creditLines.Add((expAcctId.Value, amount, $"Asset repair ({repair.RepairNumber}) — invoice {inv.PurchaseInvoiceNumber ?? inv.PurchaseInvoiceId.ToString()}"));
                }
            }
            else if (company?.DefaultExpenseAccountId.HasValue == true)
            {
                creditLines.Add((company.DefaultExpenseAccountId.Value, Math.Round(repair.RepairCost, 2), $"Asset repair ({repair.RepairNumber}) — capitalized repair cost"));
            }
            else
            {
                return;
            }
        }

        var totalCredit = Math.Round(creditLines.Sum(l => l.Amount), 2);
        if (totalCredit <= 0m) return;

        var jeNumber = await numberGenerator.GenerateAsync("JE", repair.CompanyId);
        var je = new JournalEntry(GuidGenerator.Create(), repair.CompanyId, fiscalYear.Id, postingDate, repair.TenantId)
        {
            EntryNumber = jeNumber,
            ReferenceType = "AssetRepair",
            ReferenceId = repair.Id,
            Narration = $"Asset repair ({repair.RepairNumber}) for {asset.AssetName}",
        };

        je.AddLine(
            categoryAccounts.FixedAssetAccountId,
            totalCredit,
            isDebit: true,
            description: $"Asset repair ({repair.RepairNumber}) — capitalize onto {asset.AssetName}",
            costCenterId: repair.CostCenterId,
            projectId: repair.ProjectId);

        foreach (var (accountId, amount, description) in creditLines)
        {
            je.AddLine(
                accountId,
                amount,
                isDebit: false,
                description: description,
                costCenterId: repair.CostCenterId,
                projectId: repair.ProjectId);
        }

        je.Validate();
        je.Post();
        await _journalEntryRepository.InsertAsync(je);
    }

    /// <summary>
    /// Previews the outgoing stock valuation rate (FIFO/LIFO/Moving Average/Standard Cost)
    /// for a consumed stock item at the repair's completion date without mutating the ledger.
    /// Per ERPNext commit 8adb2c3507 (set_consumed_item_rate).
    /// </summary>
    public async Task<decimal> GetConsumedItemValuationRateAsync(GetAssetRepairConsumedItemRateInput input)
    {
        if (input.ItemId == Guid.Empty || input.WarehouseId == Guid.Empty)
        {
            return 0m;
        }

        var valuationService = LazyServiceProvider?.LazyGetService<StockValuationService>();
        if (valuationService == null)
        {
            return 0m;
        }

        return await valuationService.GetOutgoingValuationRateAsync(
            input.ItemId,
            input.WarehouseId,
            input.Qty > 0m ? input.Qty : 1m,
            input.PostingDate ?? MalaysiaTime.Now,
            serialAndBatchBundleId: input.SerialAndBatchBundleId);
    }

    /// <summary>
    /// Returns eligible Expense accounts billed on a Purchase Invoice for Asset Repair cost allocation.
    /// Per ERPNext PR #66925 (get_expense_accounts): skips stock items and fixed assets, checks invoice
    /// read permission, and returns posted GL expense accounts with their unallocated repair balance.
    /// </summary>
    public async Task<List<AssetRepairExpenseAccountDto>> GetExpenseAccountsForPurchaseInvoiceAsync(Guid purchaseInvoiceId)
    {
        if (purchaseInvoiceId == Guid.Empty)
        {
            return new List<AssetRepairExpenseAccountDto>();
        }

        var piQuery = await _purchaseInvoiceRepository.WithDetailsAsync(p => p.Items);
        var invoice = await AsyncExecuter.FirstOrDefaultAsync(piQuery, p => p.Id == purchaseInvoiceId);
        if (invoice == null)
        {
            return new List<AssetRepairExpenseAccountDto>();
        }

        await AuthorizationService.CheckAsync(MyERPPermissions.PurchaseInvoices.Default);

        if (invoice.Items.Count > 0)
        {
            var itemRepo = _itemRepository ?? LazyServiceProvider?.LazyGetService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            if (itemRepo != null)
            {
                var itemIds = invoice.Items.Select(i => i.ItemId).Where(id => id != Guid.Empty).Distinct().ToList();
                var items = (await itemRepo.GetQueryableAsync())
                    .Where(i => itemIds.Contains(i.Id))
                    .ToDictionary(i => i.Id);

                var hasNonStockNonAssetItem = invoice.Items.Any(line =>
                    !items.TryGetValue(line.ItemId, out var item) || (!item.IsStockItem && !item.IsFixedAsset));
                if (!hasNonStockNonAssetItem)
                {
                    return new List<AssetRepairExpenseAccountDto>();
                }
            }
        }

        var accountRepo = _accountRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo == null)
        {
            return new List<AssetRepairExpenseAccountDto>();
        }

        // Per ERPNext PR #71736 (get_total_expense_amount): include posted debit notes/returns
        // referencing this Purchase Invoice when computing available unallocated expense.
        var relatedPiIds = new HashSet<Guid> { purchaseInvoiceId };
        var allPiQuery = await _purchaseInvoiceRepository.GetQueryableAsync();
        if (allPiQuery != null)
        {
            var debitNoteIds = allPiQuery
                .Where(p => p.ReturnAgainstId == purchaseInvoiceId
                    && (p.Status == Core.DocumentStatus.Submitted || p.Status == Core.DocumentStatus.Posted))
                .Select(p => p.Id)
                .ToList();
            foreach (var dnId in debitNoteIds) relatedPiIds.Add(dnId);
        }

        var jeQuery = await _journalEntryRepository.WithDetailsAsync(je => je.Lines);
        var journals = jeQuery
            .Where(je => je.ReferenceType == "PurchaseInvoice"
                && je.ReferenceId.HasValue
                && relatedPiIds.Contains(je.ReferenceId.Value)
                && je.Status == Core.DocumentStatus.Posted)
            .ToList();

        var glTotalsByAccount = journals
            .SelectMany(je => je.Lines)
            .GroupBy(l => l.AccountId)
            .ToDictionary(
                g => g.Key,
                g => g.Sum(l => l.IsDebit ? l.Amount : -l.Amount));

        if (glTotalsByAccount.Count == 0)
        {
            return new List<AssetRepairExpenseAccountDto>();
        }

        var accountIds = glTotalsByAccount.Keys.ToList();
        var expenseAccounts = (await accountRepo.GetQueryableAsync())
            .Where(a => accountIds.Contains(a.Id) && a.AccountType == MyERP.Accounting.AccountType.Expense)
            .OrderBy(a => a.AccountCode)
            .ThenBy(a => a.AccountName)
            .ToList();

        if (expenseAccounts.Count == 0)
        {
            return new List<AssetRepairExpenseAccountDto>();
        }

        var repairQuery = await _repository.WithDetailsAsync(r => r.Invoices);
        var allocatedByAccount = repairQuery
            .Where(r => r.Status == AssetRepairStatus.Completed)
            .ToList()
            .SelectMany(r => r.Invoices)
            .Where(i => i.PurchaseInvoiceId == purchaseInvoiceId && i.ExpenseAccountId.HasValue)
            .GroupBy(i => i.ExpenseAccountId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(i => i.RepairCost));

        return expenseAccounts.Select(a =>
        {
            var glTotal = glTotalsByAccount.GetValueOrDefault(a.Id);
            var allocated = allocatedByAccount.GetValueOrDefault(a.Id);
            return new AssetRepairExpenseAccountDto
            {
                AccountId = a.Id,
                AccountCode = a.AccountCode,
                AccountName = a.AccountName,
                UnallocatedAmount = Math.Round(glTotal - allocated, 2)
            };
        }).ToList();
    }

    private async Task ValidateCostCenterAsync(Guid companyId, Guid? costCenterId)
    {
        if (!costCenterId.HasValue || costCenterId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var ccRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Accounting.Entities.CostCenter, Guid>>();
        if (ccRepo == null)
            return;

        var cc = await ccRepo.FindAsync(costCenterId.Value)
            ?? (await ccRepo.GetQueryableAsync())?.FirstOrDefault(c => c.Id == costCenterId.Value);
        if (cc == null)
            return;

        if (companyId != Guid.Empty && cc.CompanyId != Guid.Empty && cc.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("costCenterCompany", cc.CompanyId)
                .WithData("documentCompany", companyId);
        }
        if (cc.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
        }
    }

    private async Task ValidateProjectCompanyAsync(Guid companyId, Guid? projectId)
    {
        if (!projectId.HasValue || projectId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var projectRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
        if (projectRepo == null)
            return;

        var project = await projectRepo.FindAsync(projectId.Value)
            ?? (await projectRepo.GetQueryableAsync())?.FirstOrDefault(p => p.Id == projectId.Value);
        if (project == null)
            return;

        if (companyId != Guid.Empty && project.CompanyId != Guid.Empty && project.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("projectCompany", project.CompanyId)
                .WithData("documentCompany", companyId);
        }
    }
}
