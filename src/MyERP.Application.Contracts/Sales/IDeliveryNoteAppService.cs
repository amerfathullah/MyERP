using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;

namespace MyERP.Sales;

public interface IDeliveryNoteAppService : IApplicationService
{
    Task<DeliveryNoteDto> GetAsync(Guid id);
    Task<PagedResultDto<DeliveryNoteDto>> GetListAsync(CompanyFilteredPagedRequestDto input);
    Task<DeliveryNoteDto> CreateAsync(CreateDeliveryNoteDto input);
    Task<DeliveryNoteDto> UpdateAsync(Guid id, CreateDeliveryNoteDto input);
    Task<DeliveryNoteDto> SubmitAsync(Guid id);
    Task<DeliveryNoteDto> CancelAsync(Guid id);
    Task<DeliveryNoteDto> AmendAsync(Guid id);
    Task<DeliveryNoteDto> CloseAsync(Guid id);
    Task<DeliveryNoteDto> ReopenAsync(Guid id);
    Task<DeliveryNoteDto> CloseItemAsync(Guid id, Guid itemId);
    Task<DeliveryNoteDto> ReopenItemAsync(Guid id, Guid itemId);
    Task<BulkOperationResultDto> BulkSubmitAsync(List<Guid> ids);
    Task<int> RecalculateReturnedDeliveryNotesBillingStatusAsync();
    Task<DeliveryNoteDto> UpdateSalesTeamAsync(Guid id, List<SalesTeamAllocationInputDto> input);
}
