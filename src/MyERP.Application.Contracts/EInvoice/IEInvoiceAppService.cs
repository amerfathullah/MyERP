using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;

namespace MyERP.EInvoice;

public interface IEInvoiceAppService : IApplicationService
{
    Task<EInvoiceSubmissionDto> SubmitAsync(SubmitEInvoiceDto input);
    Task<BatchSubmitResultDto> BatchSubmitAsync(BatchSubmitEInvoiceDto input);
    Task<EInvoiceSubmissionDto> GetStatusAsync(Guid submissionId);
    Task<EInvoiceSubmissionDto> CancelAsync(CancelEInvoiceDto input);
    Task<EInvoiceSubmissionDto> RejectAsync(RejectEInvoiceDto input);
    Task<LhdnRecentDocumentDto> RejectDocumentByUuidAsync(RejectLhdnDocumentByUuidDto input);
    Task<LhdnRecentDocumentsResultDto> GetRecentDocumentsAsync(GetRecentLhdnDocumentsDto input);
    Task<LhdnRecentDocumentsResultDto> SearchDocumentsAsync(SearchLhdnDocumentsDto input);
    Task<LhdnDocumentRawDto> GetDocumentRawAsync(string documentUuid);
    Task<LhdnDocumentDetailsDto> GetDocumentDetailsAsync(string documentUuid);
    Task<LhdnNotificationsResultDto> GetNotificationsAsync(GetLhdnNotificationsDto input);
    Task<PagedResultDto<EInvoiceSubmissionDto>> GetListAsync(GetEInvoiceSubmissionListDto input);
    Task<EInvoiceSubmissionDto> SubmitConsolidatedAsync(SubmitEInvoiceDto input);
    Task<List<Guid>> ConsolidateInvoicesAsync(ConsolidateInvoicesDto input);
    Task<TaxpayerSearchResultDto> SearchTaxpayerAsync(SearchTaxpayerDto input);
    Task<TaxpayerTinValidationResultDto> ValidateTaxpayerTinAsync(ValidateTaxpayerTinDto input);
    Task<List<LhdnStatusReportItemDto>> GetSalesStatusReportAsync(LhdnStatusReportRequestDto input);
    Task<List<LhdnStatusReportItemDto>> GetPurchaseStatusReportAsync(LhdnStatusReportRequestDto input);
    Task<LhdnVatReportDto> GetVatReportAsync(LhdnVatReportRequestDto input);
    Task<LhdnDashboardStatsDto> GetDashboardStatsAsync(Guid? companyId);
    Task<List<LhdnMonthlyTrendDto>> GetMonthlyTrendAsync(Guid? companyId);
    Task<List<ConsolidationCandidateDto>> GetConsolidationCandidatesAsync(GetConsolidationCandidatesInputDto input);
    Task<PagedResultDto<EInvoiceConsolidationDto>> GetConsolidationsAsync(GetConsolidationsInputDto input);
    Task<PagedResultDto<LhdnSuccessLogDto>> GetSuccessLogsAsync(GetLhdnSuccessLogsInputDto input);
    Task<EInvoiceSubmissionDto> RefreshStatusAsync(Guid submissionId);
}
