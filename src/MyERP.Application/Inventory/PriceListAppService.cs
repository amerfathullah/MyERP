using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;

namespace MyERP.Inventory;

[Authorize(MyERPPermissions.Items.Default)]
public class PriceListAppService :
    CrudAppService<PriceList, PriceListDto, Guid, PagedAndSortedResultRequestDto, CreateUpdatePriceListDto>,
    IPriceListAppService
{
    public PriceListAppService(IRepository<PriceList, Guid> repository)
        : base(repository)
    {
        GetPolicyName = MyERPPermissions.Items.Default;
        GetListPolicyName = MyERPPermissions.Items.Default;
        CreatePolicyName = MyERPPermissions.Items.Create;
        UpdatePolicyName = MyERPPermissions.Items.Edit;
        DeletePolicyName = MyERPPermissions.Items.Delete;
    }

    private async Task EnsureUniqueNameAsync(string name, Guid? companyId, Guid? excludeId = null)
    {
        var query = await Repository.GetQueryableAsync();
        if (query == null) return;

        var normalized = name.Trim().ToLowerInvariant();
        var duplicate = await AsyncExecuter.AnyAsync(query.Where(pl =>
            (!excludeId.HasValue || pl.Id != excludeId.Value) &&
            pl.CompanyId == companyId &&
            pl.Name.ToLower() == normalized));

        if (duplicate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("field", nameof(PriceList.Name))
                .WithData("value", name.Trim())
                .WithData("detail", $"Price List '{name.Trim()}' already exists.");
        }
    }

    /// <summary>
    /// Prevents changing CurrencyCode when Item Prices already exist in this Price List
    /// per ERPNext price_list.py validate_currency_change().
    /// </summary>
    private async Task ValidateCurrencyChangeAsync(PriceList existing, string newCurrencyCode)
    {
        var normalizedNew = Check.NotNullOrWhiteSpace(newCurrencyCode, nameof(newCurrencyCode), 10).Trim().ToUpperInvariant();
        if (string.Equals(existing.CurrencyCode, normalizedNew, StringComparison.OrdinalIgnoreCase))
            return;

        var itemPriceRepo = LazyServiceProvider?.LazyGetService<IRepository<ItemPrice, Guid>>();
        if (itemPriceRepo == null) return;

        var itemPriceQuery = await itemPriceRepo.GetQueryableAsync();
        if (itemPriceQuery == null) return;

        var count = await AsyncExecuter.CountAsync(itemPriceQuery.Where(ip => ip.PriceListId == existing.Id));
        if (count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(PriceList.CurrencyCode))
                .WithData("priceList", existing.Name)
                .WithData("itemPriceCount", count)
                .WithData("detail", $"Currency of Price List '{existing.Name}' cannot be changed because it has {count} Item Prices in {existing.CurrencyCode}. Create a new Price List for {normalizedNew} instead.");
        }
    }

    /// <summary>
    /// Prevents unchecking IsSelling or IsBuying when the Price List is referenced as a default
    /// by Customers, Customer Groups, or Suppliers per ERPNext price_list.py validate_side_not_used_as_default().
    /// </summary>
    private async Task ValidateSideNotUsedAsDefaultAsync(PriceList existing, bool newIsSelling, bool newIsBuying)
    {
        if (existing.IsSelling && !newIsSelling)
        {
            var customerRepo = LazyServiceProvider?.LazyGetService<IRepository<Customer, Guid>>();
            if (customerRepo != null)
            {
                var customerQuery = await customerRepo.GetQueryableAsync();
                if (customerQuery != null && await AsyncExecuter.AnyAsync(customerQuery.Where(c => c.DefaultPriceListId == existing.Id)))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("field", nameof(PriceList.IsSelling))
                        .WithData("detail", $"Price List '{existing.Name}' is the default in Customer, so it must stay applicable for Selling.");
                }
            }

            var groupRepo = LazyServiceProvider?.LazyGetService<IRepository<CustomerGroup, Guid>>();
            if (groupRepo != null)
            {
                var groupQuery = await groupRepo.GetQueryableAsync();
                if (groupQuery != null && await AsyncExecuter.AnyAsync(groupQuery.Where(g => g.DefaultPriceListId == existing.Id)))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("field", nameof(PriceList.IsSelling))
                        .WithData("detail", $"Price List '{existing.Name}' is the default in Customer Group, so it must stay applicable for Selling.");
                }
            }
        }

        if (existing.IsBuying && !newIsBuying)
        {
            var supplierRepo = LazyServiceProvider?.LazyGetService<IRepository<Supplier, Guid>>();
            if (supplierRepo != null)
            {
                var supplierQuery = await supplierRepo.GetQueryableAsync();
                if (supplierQuery != null && await AsyncExecuter.AnyAsync(supplierQuery.Where(s => s.DefaultPriceListId == existing.Id)))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("field", nameof(PriceList.IsBuying))
                        .WithData("detail", $"Price List '{existing.Name}' is the default in Supplier, so it must stay applicable for Buying.");
                }
            }
        }
    }

    [Authorize(MyERPPermissions.Items.Create)]
    public override async Task<PriceListDto> CreateAsync(CreateUpdatePriceListDto input)
    {
        if (!input.IsSelling && !input.IsBuying)
        {
            throw new BusinessException("MyERP:05018")
                .WithData("message", "A price list must apply to Buying, Selling, or both.");
        }

        var trimmedName = Check.NotNullOrWhiteSpace(input.Name, nameof(input.Name), PriceListConsts.MaxNameLength).Trim();
        await EnsureUniqueNameAsync(trimmedName, input.CompanyId);

        var result = await base.CreateAsync(input);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "PriceList", result.Id,
                "Created", result.CompanyId ?? Guid.Empty,
                result.Name, "Draft", "Active", CurrentUser.Id,
                $"Price list '{result.Name}' created", CurrentTenant.Id));
        }

        return result;
    }

    [Authorize(MyERPPermissions.Items.Edit)]
    public override async Task<PriceListDto> UpdateAsync(Guid id, CreateUpdatePriceListDto input)
    {
        if (!input.IsSelling && !input.IsBuying)
        {
            throw new BusinessException("MyERP:05018")
                .WithData("message", "A price list must apply to Buying, Selling, or both.");
        }

        var existing = await Repository.GetAsync(id);
        var trimmedName = Check.NotNullOrWhiteSpace(input.Name, nameof(input.Name), PriceListConsts.MaxNameLength).Trim();
        await EnsureUniqueNameAsync(trimmedName, input.CompanyId, id);
        await ValidateCurrencyChangeAsync(existing, input.CurrencyCode);
        await ValidateSideNotUsedAsDefaultAsync(existing, input.IsSelling, input.IsBuying);

        existing.SetName(trimmedName);
        existing.SetCurrencyCode(input.CurrencyCode);
        existing.IsSelling = input.IsSelling;
        existing.IsBuying = input.IsBuying;
        existing.IsDefault = input.IsDefault;
        existing.CompanyId = input.CompanyId;

        await Repository.UpdateAsync(existing, autoSave: true);
        var result = await MapToGetOutputDtoAsync(existing);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "PriceList", result.Id,
                "Updated", result.CompanyId ?? Guid.Empty,
                result.Name, "Active", "Active", CurrentUser.Id,
                $"Price list '{result.Name}' updated", CurrentTenant.Id));
        }

        return result;
    }

    protected override async Task<PriceList> MapToEntityAsync(CreateUpdatePriceListDto createInput)
    {
        var priceList = new PriceList(
            GuidGenerator.Create(),
            createInput.Name,
            createInput.CurrencyCode,
            createInput.IsSelling,
            createInput.IsBuying,
            CurrentTenant.Id)
        {
            IsDefault = createInput.IsDefault,
            CompanyId = createInput.CompanyId,
        };

        return await Task.FromResult(priceList);
    }

    protected override async Task MapToEntityAsync(CreateUpdatePriceListDto updateInput, PriceList entity)
    {
        entity.SetName(updateInput.Name);
        entity.SetCurrencyCode(updateInput.CurrencyCode);
        entity.IsSelling = updateInput.IsSelling;
        entity.IsBuying = updateInput.IsBuying;
        entity.IsDefault = updateInput.IsDefault;
        entity.CompanyId = updateInput.CompanyId;

        await Task.CompletedTask;
    }
}
