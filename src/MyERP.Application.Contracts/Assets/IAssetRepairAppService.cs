using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;

namespace MyERP.Assets;

public interface IAssetRepairAppService : IApplicationService
{
    Task<AssetRepairDto> GetAsync(Guid id);
    Task<PagedResultDto<AssetRepairDto>> GetListAsync(CompanyFilteredPagedRequestDto input);
    Task<AssetRepairDto> CreateAsync(CreateUpdateAssetRepairDto input);
    Task<AssetRepairDto> UpdateAsync(Guid id, CreateUpdateAssetRepairDto input);
    Task DeleteAsync(Guid id);
    Task<AssetRepairDto> CompleteAsync(Guid id);
    Task<AssetRepairDto> CancelAsync(Guid id);
    Task<List<AssetRepairExpenseAccountDto>> GetExpenseAccountsForPurchaseInvoiceAsync(Guid purchaseInvoiceId);
    Task<decimal> GetConsumedItemValuationRateAsync(GetAssetRepairConsumedItemRateInput input);
}
