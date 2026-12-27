using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;

namespace MyERP.Sales;

public interface ISubscriptionAppService : IApplicationService
{
    Task<PagedResultDto<SubscriptionDto>> GetListAsync(CompanyFilteredPagedRequestDto input);
    Task<SubscriptionDto> GetAsync(Guid id);
    Task<SubscriptionDto> CreateAsync(CreateSubscriptionDto input);
    Task<SubscriptionDto> UpdateAsync(Guid id, UpdateSubscriptionDto input);
    Task<SubscriptionDto> CancelAsync(Guid id);
    Task<SubscriptionDto> PauseAsync(Guid id);
    Task<SubscriptionDto> ReactivateAsync(Guid id);
    Task<SubscriptionDto> RestartAsync(Guid id, DateTime? restartDate = null);
    Task<SubscriptionDto> SyncStatusAsync(Guid id, DateTime? asOfDate = null);
    Task<SubscriptionDto> AdvancePeriodAsync(Guid id);
    Task<GeneratedInvoiceDto> GenerateInvoiceAsync(Guid id);
    Task<List<GeneratedInvoiceDto>> GenerateCatchUpInvoicesAsync(Guid id);
    Task<List<SubscriptionInvoiceListItemDto>> GetInvoicesAsync(Guid id);
    Task<PlanDimensionsDto> GetPlanDimensionsAsync(Guid itemId, Guid companyId, string? partyType = null);
}
