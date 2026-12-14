using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

[Authorize(MyERPPermissions.Items.Default)]
public class BrandAppService : ApplicationService, IBrandAppService
{
    private readonly IRepository<Brand, Guid> _repository;

    public BrandAppService(IRepository<Brand, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<BrandDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var totalCount = query.Count();
        var items = query.OrderBy(b => b.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<BrandDto>(totalCount, items.Select(ObjectMapper.Map<Brand, BrandDto>).ToList());
    }

    public async Task<BrandDto> GetAsync(Guid id)
        => ObjectMapper.Map<Brand, BrandDto>(await _repository.GetAsync(id));

    [Authorize(MyERPPermissions.Items.Create)]
    public async Task<BrandDto> CreateAsync(CreateUpdateBrandDto input)
    {
        await ValidateBrandDefaultsAsync(input);

        var brand = new Brand(GuidGenerator.Create(), input.Name, CurrentTenant.Id)
        {
            Description = input.Description,
            DefaultWarehouseId = input.DefaultWarehouseId,
            DefaultIncomeAccountId = input.DefaultIncomeAccountId,
            DefaultExpenseAccountId = input.DefaultExpenseAccountId,
            IsActive = input.IsActive,
        };
        await _repository.InsertAsync(brand);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Brand", brand.Id,
            "Created", Guid.Empty,
            brand.Name, "Draft", "Active", CurrentUser.Id,
            $"Brand '{brand.Name}' created", CurrentTenant.Id));

        return ObjectMapper.Map<Brand, BrandDto>(brand);
    }

    [Authorize(MyERPPermissions.Items.Edit)]
    public async Task<BrandDto> UpdateAsync(Guid id, CreateUpdateBrandDto input)
    {
        await ValidateBrandDefaultsAsync(input);

        var brand = await _repository.GetAsync(id);
        brand.Rename(input.Name);
        brand.Description = input.Description;
        brand.DefaultWarehouseId = input.DefaultWarehouseId;
        brand.DefaultIncomeAccountId = input.DefaultIncomeAccountId;
        brand.DefaultExpenseAccountId = input.DefaultExpenseAccountId;
        brand.IsActive = input.IsActive;
        await _repository.UpdateAsync(brand);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Brand", brand.Id,
            "Updated", Guid.Empty,
            brand.Name, "Active", "Active", CurrentUser.Id,
            $"Brand '{brand.Name}' updated", CurrentTenant.Id));

        return ObjectMapper.Map<Brand, BrandDto>(brand);
    }

    [Authorize(MyERPPermissions.Items.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);

    private async Task ValidateBrandDefaultsAsync(CreateUpdateBrandDto input)
    {
        if (LazyServiceProvider == null)
            return;

        if (input.DefaultWarehouseId.HasValue && input.DefaultWarehouseId.Value != Guid.Empty)
        {
            var whRepo = LazyServiceProvider.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var wh = await whRepo.FindAsync(input.DefaultWarehouseId.Value)
                    ?? (await whRepo.GetQueryableAsync())?.FirstOrDefault(w => w.Id == input.DefaultWarehouseId.Value);
                if (wh?.IsGroup == true)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock)
                        .WithData("warehouse", wh.Name);
                }
            }
        }

        var accountIds = new[]
        {
            input.DefaultIncomeAccountId ?? Guid.Empty,
            input.DefaultExpenseAccountId ?? Guid.Empty,
        }.Where(id => id != Guid.Empty).Distinct().ToList();

        if (accountIds.Count > 0)
        {
            var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>();
            if (accountRepo != null)
            {
                IQueryable<Accounting.Entities.Account>? queryable = null;
                foreach (var accountId in accountIds)
                {
                    var acc = await accountRepo.FindAsync(accountId);
                    if (acc == null)
                    {
                        queryable ??= await accountRepo.GetQueryableAsync();
                        acc = queryable?.FirstOrDefault(a => a.Id == accountId);
                    }
                    if (acc?.IsGroup == true)
                    {
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                            .WithData("accountCode", acc.AccountCode)
                            .WithData("accountName", acc.AccountName);
                    }
                }
            }
        }
    }
}
