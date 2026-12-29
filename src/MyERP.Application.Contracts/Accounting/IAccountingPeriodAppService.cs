using System;
using System.Threading.Tasks;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;

namespace MyERP.Accounting;

public interface IAccountingPeriodAppService : IApplicationService
{
    Task<PagedResultDto<AccountingPeriodDto>> GetListAsync(CompanyFilteredPagedRequestDto input);
    Task<AccountingPeriodDto> CloseAsync(Guid id);
}
