using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

using MyERP;

namespace MyERP.Inventory;

public class WarehouseAppService :
    CrudAppService<
        Warehouse,
        WarehouseDto,
        Guid,
        GetWarehouseListDto,
        CreateUpdateWarehouseDto>,
    IWarehouseAppService
{
    public WarehouseAppService(IRepository<Warehouse, Guid> repository)
        : base(repository)
    {
        GetPolicyName = MyERPPermissions.Warehouses.Default;
        GetListPolicyName = MyERPPermissions.Warehouses.Default;
        CreatePolicyName = MyERPPermissions.Warehouses.Create;
        UpdatePolicyName = MyERPPermissions.Warehouses.Edit;
        DeletePolicyName = MyERPPermissions.Warehouses.Delete;
    }

    public override async Task<PagedResultDto<WarehouseDto>> GetListAsync(GetWarehouseListDto input)
    {
        var filter = input.Filter;

        if (string.IsNullOrWhiteSpace(filter))
        {
            return await base.GetListAsync(input);
        }

        await CheckGetListPolicyAsync();

        var queryable = await Repository.GetQueryableAsync();

        queryable = queryable.Where(w =>
            w.IsActive
            && (!input.CompanyId.HasValue || w.CompanyId == input.CompanyId.Value)
            && (w.Name.Contains(filter)
                || (w.WarehouseCode != null && w.WarehouseCode.Contains(filter))));

        var totalCount = queryable.Count();
        var items = queryable
            .OrderBy(w => w.Name)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        return new PagedResultDto<WarehouseDto>(
            totalCount,
            items.Select(ObjectMapper.Map<Warehouse, WarehouseDto>).ToList());
    }

    public override async Task<WarehouseDto> CreateAsync(CreateUpdateWarehouseDto input)
    {
        await ValidateParentWarehouseAsync(input.CompanyId, null, input.ParentWarehouseId);

        // Inherit DefaultAccountId from parent warehouse if unassigned (per ERPNext PR #58036)
        if (!input.IsGroup && !input.DefaultAccountId.HasValue && input.ParentWarehouseId.HasValue)
        {
            var parent = await Repository.FindAsync(input.ParentWarehouseId.Value);
            if (parent?.DefaultAccountId.HasValue == true)
            {
                input.DefaultAccountId = parent.DefaultAccountId;
            }
        }

        // Per ERPNext PR #59191 / commit db6e089109: validate warehouse account belongs to company
        await ValidateAccountCompanyAsync(input.DefaultAccountId, input.CompanyId);

        var result = await base.CreateAsync(input);
        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Warehouse", result.Id,
            "Created", result.CompanyId,
            result.Name, "Draft", "Active", CurrentUser.Id,
            $"Warehouse '{result.Name}' created", CurrentTenant.Id));
        return result;
    }

    public override async Task<WarehouseDto> UpdateAsync(Guid id, CreateUpdateWarehouseDto input)
    {
        await ValidateParentWarehouseAsync(input.CompanyId, id, input.ParentWarehouseId);

        var existing = await Repository.FindAsync(id);
        if (existing != null && existing.IsGroup && !input.IsGroup)
        {
            var whQuery = await Repository.GetQueryableAsync();
            if (whQuery.Any(w => w.ParentWarehouseId == id))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot convert a Group Warehouse with existing child warehouses into a leaf warehouse.");
            }
        }

        // Per ERPNext PR #59191 / commit db6e089109: validate warehouse account belongs to company
        await ValidateAccountCompanyAsync(input.DefaultAccountId, input.CompanyId);

        var result = await base.UpdateAsync(id, input);
        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Warehouse", result.Id,
            "Updated", result.CompanyId,
            result.Name, "Active", "Active", CurrentUser.Id,
            $"Warehouse '{result.Name}' updated", CurrentTenant.Id));
        return result;
    }

    protected override Warehouse MapToEntity(CreateUpdateWarehouseDto input)
    {
        var entity = new Warehouse(
            GuidGenerator.Create(),
            input.CompanyId,
            input.Name,
            CurrentTenant.Id);
        MapUpdateFields(input, entity);
        return entity;
    }

    protected override void MapToEntity(CreateUpdateWarehouseDto input, Warehouse entity)
    {
        entity.SetName(input.Name);
        entity.CompanyId = input.CompanyId;
        MapUpdateFields(input, entity);
    }

    private static void MapUpdateFields(CreateUpdateWarehouseDto input, Warehouse entity)
    {
        entity.BranchId = input.BranchId;
        entity.WarehouseCode = input.WarehouseCode;
        entity.Address = input.Address;
        entity.City = input.City;
        entity.State = input.State;
        entity.PostalCode = input.PostalCode;
        entity.Country = input.Country;
        entity.ParentWarehouseId = input.ParentWarehouseId;
        entity.IsGroup = input.IsGroup;
        entity.IsActive = input.IsActive;
        entity.WarehouseType = input.WarehouseType;
        entity.DefaultAccountId = input.DefaultAccountId;
    }

    /// <summary>
    /// Prevent deletion of warehouses with stock (Bin entries exist).
    /// </summary>
    public override async Task DeleteAsync(Guid id)
    {
        var binRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Bin, Guid>>();
        var binQuery = await binRepo.GetQueryableAsync();
        var hasStock = binQuery.Any(b => b.WarehouseId == id && b.ActualQty != 0);

        if (hasStock)
        {
            throw new BusinessException(MyERPDomainErrorCodes.WarehouseCannotBeDeleted)
                .WithData("reason", "Warehouse has non-zero stock. Transfer or reconcile stock first.");
        }

        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var sleQuery = await sleRepo.GetQueryableAsync();
        var hasHistory = sleQuery.Any(s => s.WarehouseId == id);

        if (hasHistory)
        {
            throw new BusinessException(MyERPDomainErrorCodes.WarehouseCannotBeDeleted)
                .WithData("reason", "Warehouse has stock ledger history. Deactivate instead of deleting.");
        }

        var whQuery = await Repository.GetQueryableAsync();
        if (whQuery.Any(w => w.ParentWarehouseId == id))
        {
            throw new BusinessException(MyERPDomainErrorCodes.WarehouseCannotBeDeleted)
                .WithData("reason", "Warehouse has child warehouses. Reassign or delete child warehouses first.");
        }

        await base.DeleteAsync(id);
    }

    protected override async Task<IQueryable<Warehouse>> CreateFilteredQueryAsync(GetWarehouseListDto input)
    {
        var query = await base.CreateFilteredQueryAsync(input);
        // Only filters by active — group warehouses are deliberately included here (tree/hierarchy
        // views need them); callers that need leaf-only warehouses (e.g. stock transfer dropdowns)
        // filter IsGroup out client-side. Group warehouses are still blocked from receiving stock at
        // posting time (StockPostingService/StockEntryManager), so this list including them is safe.
        query = query.Where(w => w.IsActive);
        if (input.CompanyId.HasValue)
        {
            query = query.Where(w => w.CompanyId == input.CompanyId.Value);
        }
        return query;
    }

    private async Task ValidateParentWarehouseAsync(Guid companyId, Guid? currentId, Guid? parentWarehouseId)
    {
        if (!parentWarehouseId.HasValue || parentWarehouseId.Value == Guid.Empty) return;

        if (currentId.HasValue && parentWarehouseId.Value == currentId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidParentWarehouse)
                .WithData("warehouseId", currentId.Value);
        }

        var parent = await Repository.FindAsync(parentWarehouseId.Value);
        if (parent == null) return;

        if (companyId != Guid.Empty && parent.CompanyId != Guid.Empty && parent.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("parentCompany", parent.CompanyId)
                .WithData("warehouseCompany", companyId);
        }

        if (!parent.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Parent Warehouse '{parent.Name}' must be a group warehouse.");
        }

        if (currentId.HasValue)
        {
            var visited = new System.Collections.Generic.HashSet<Guid> { currentId.Value };
            var cursor = parent.ParentWarehouseId;
            while (cursor.HasValue)
            {
                if (!visited.Add(cursor.Value))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.InvalidParentWarehouse)
                        .WithData("warehouseId", currentId.Value)
                        .WithData("detail", "Circular parent hierarchy detected in Warehouse tree.");
                }

                var ancestor = await Repository.FindAsync(cursor.Value);
                cursor = ancestor?.ParentWarehouseId;
            }
        }
    }

    private async Task ValidateAccountCompanyAsync(Guid? accountId, Guid companyId)
    {
        if (!accountId.HasValue || accountId.Value == Guid.Empty) return;

        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.Account, Guid>>();
        var account = await accountRepo.FindAsync(accountId.Value);
        if (account != null)
        {
            if (account.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Account '{account.AccountName}' does not belong to Company.");
            }
            if (account.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group account '{account.AccountName}' cannot be assigned as a warehouse default account.");
            }
        }
    }

    /// <summary>
    /// Builds permission-scoped warehouse search results with stock display per ERPNext PR #72809
    /// (<c>controllers/queries.py: warehouse_query</c>):
    /// - Joins ONLY bins the user is permitted to read (never exposing restricted or other-company warehouse stock).
    /// - Orders by readable stock descending (falling back to 0 so hidden stock never affects sort order).
    /// - Shows <c>"Actual Qty : {qty}"</c> ONLY when a readable bin exists for that warehouse, and
    ///   <c>null</c> (no quantity, rather than <c>0</c>) when the user lacks Bin read permission or no readable bin exists.
    /// </summary>
    public static System.Collections.Generic.IReadOnlyList<WarehouseSearchStockResult> BuildPermissionScopedWarehouseSearchResults(
        System.Collections.Generic.IEnumerable<(Guid WarehouseId, string WarehouseName)> warehouses,
        System.Collections.Generic.IReadOnlyDictionary<Guid, decimal>? readableBinsByWarehouseId,
        bool hasBinReadPermission)
    {
        if (warehouses == null)
        {
            return Array.Empty<WarehouseSearchStockResult>();
        }

        var list = warehouses
            .Select(w =>
            {
                decimal? readableQty = hasBinReadPermission
                    && readableBinsByWarehouseId != null
                    && readableBinsByWarehouseId.TryGetValue(w.WarehouseId, out var qty)
                    ? Math.Round(qty, 2, MidpointRounding.AwayFromZero)
                    : null;

                var label = readableQty.HasValue
                    ? $"Actual Qty : {readableQty.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}"
                    : null;

                return new WarehouseSearchStockResult(w.WarehouseId, w.WarehouseName, readableQty, label);
            })
            .ToList();

        if (hasBinReadPermission)
        {
            return list
                .OrderByDescending(r => r.ReadableActualQty ?? 0m)
                .ThenBy(r => r.WarehouseName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return list
            .OrderBy(r => r.WarehouseName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public readonly record struct WarehouseSearchStockResult(
    Guid WarehouseId,
    string WarehouseName,
    decimal? ReadableActualQty,
    string? ActualQtyLabel);
