using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;

namespace MyERP.Accounting;

public interface IExchangeRateRevaluationAppService : IApplicationService
{
    Task<PagedResultDto<ExchangeRateRevaluationDto>> GetListAsync(GetExchangeRateRevaluationListDto input);
    Task<ExchangeRateRevaluationDetailDto> GetAsync(Guid id);

    /// <summary>Balances with a gain or loss on a date, before a revaluation is saved.</summary>
    Task<List<RevaluationAccountDto>> GetEligibleAccountsAsync(Guid companyId, DateTime postingDate, decimal roundingLossAllowance);

    Task<ExchangeRateRevaluationDetailDto> CreateAsync(CreateRevaluationDto input);
    Task<ExchangeRateRevaluationDetailDto> SubmitAsync(Guid id);
    Task<ExchangeRateRevaluationDetailDto> CancelAsync(Guid id);

    /// <summary>Deletes a draft revaluation.</summary>
    Task DeleteAsync(Guid id);

    Task<ExchangeRateRevaluationDetailDto> CreateJournalsAsync(Guid id);
    Task<ExchangeRateRevaluationDetailDto> CreateReversalsAsync(Guid id);
}
