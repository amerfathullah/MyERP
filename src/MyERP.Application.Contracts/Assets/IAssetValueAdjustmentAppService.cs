using System;
using System.Threading.Tasks;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;

namespace MyERP.Assets;

public interface IAssetValueAdjustmentAppService : IApplicationService
{
    Task<AssetValueAdjustmentDto> GetAsync(Guid id);
    Task<PagedResultDto<AssetValueAdjustmentDto>> GetListAsync(CompanyFilteredPagedRequestDto input);
    Task<AssetCurrentValueDto> GetCurrentValueAsync(Guid assetId, DateTime date, Guid? financeBookId = null);
    Task<AssetValueAdjustmentDto> CreateAsync(CreateUpdateAssetValueAdjustmentDto input);
    Task<AssetValueAdjustmentDto> UpdateAsync(Guid id, CreateUpdateAssetValueAdjustmentDto input);
    Task DeleteAsync(Guid id);
    Task<AssetValueAdjustmentDto> SubmitAsync(Guid id);
    Task<AssetValueAdjustmentDto> CancelAsync(Guid id);
}
