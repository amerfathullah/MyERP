using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;

namespace MyERP.Accounting;

public interface IInvoiceDiscountingAppService : IApplicationService
{
    Task<PagedResultDto<InvoiceDiscountingDto>> GetListAsync(PagedAndSortedResultRequestDto input, Guid? companyId = null);
    Task<InvoiceDiscountingDto> GetAsync(Guid id);

    /// <summary>Sales Invoices eligible to be newly pledged (posted, has outstanding, not already pledged elsewhere).</summary>
    Task<List<InvoiceForDiscountingDto>> GetEligibleInvoicesAsync(
        Guid companyId,
        Guid? customerId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        decimal? minAmount = null,
        decimal? maxAmount = null);

    Task<DiscountingCalculationResultDto> CalculateAsync(CalculateDiscountingDto input);

    Task<InvoiceDiscountingDto> CreateAsync(CreateInvoiceDiscountingDto input);

    /// <summary>Updates a Draft Invoice Discounting document's accounts and pledged invoices.</summary>
    Task<InvoiceDiscountingDto> UpdateAsync(Guid id, CreateInvoiceDiscountingDto input);

    /// <summary>Deletes a Draft Invoice Discounting document.</summary>
    Task DeleteAsync(Guid id);

    /// <summary>Draft -&gt; Sanctioned. Posts the AR-swap Journal Entry moving each invoice's receivable to the holding account.</summary>
    Task<InvoiceDiscountingDto> SubmitAsync(Guid id, SubmitInvoiceDiscountingDto input);

    /// <summary>Sanctioned -&gt; Disbursed. Posts the loan-disbursement Journal Entry (bank pays out and moves AR Credit -&gt; AR Discounted).</summary>
    Task<InvoiceDiscountingDto> DisburseAsync(Guid id, DisburseInvoiceDiscountingDto input);

    /// <summary>Disbursed -&gt; Settled. Posts the loan-settlement Journal Entry (repays loan and moves unpaid AR Discounted -&gt; AR Unpaid).</summary>
    Task<InvoiceDiscountingDto> SettleAsync(Guid id, DateTime? settlementDate = null);

    /// <summary>Cancels from Draft/Sanctioned/Disbursed, reversing whichever GL entries were posted so far.</summary>
    Task<InvoiceDiscountingDto> CancelAsync(Guid id);

    /// <summary>Resolves the receivable GL account for a discounted Sales Invoice (AR Credit / AR Discounted / AR Unpaid).</summary>
    Task<Guid?> GetPartyAccountForSalesInvoiceAsync(Guid salesInvoiceId);
}
