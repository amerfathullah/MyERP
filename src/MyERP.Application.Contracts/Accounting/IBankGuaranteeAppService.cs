using System;
using System.Threading.Tasks;
using Volo.Abp.Application.Services;

namespace MyERP.Accounting;

public interface IBankGuaranteeAppService : ICrudAppService<
    BankGuaranteeDto,
    Guid,
    GetBankGuaranteeListInput,
    CreateUpdateBankGuaranteeDto,
    CreateUpdateBankGuaranteeDto>
{
    Task<BankGuaranteeDto> SubmitAsync(Guid id);
    Task<BankGuaranteeDto> CancelAsync(Guid id);

    /// <summary>Fetches party, amount, and project defaults from a Sales Order (Receiving) or Purchase Order (Providing).</summary>
    Task<BankGuaranteeVoucherDetailsDto> GetVoucherDetailsAsync(BankGuaranteeType bgType, Guid referenceDocId);
}
