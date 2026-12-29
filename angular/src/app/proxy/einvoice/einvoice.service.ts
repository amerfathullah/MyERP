import type { BatchSubmitEInvoiceDto, BatchSubmitResultDto, CancelEInvoiceDto, ConsolidateInvoicesDto, ConsolidationCandidateDto, EInvoiceConsolidationDto, EInvoiceSubmissionDto, GetConsolidationCandidatesInputDto, GetConsolidationsInputDto, GetEInvoiceSubmissionListDto, GetLhdnNotificationsDto, GetLhdnSuccessLogsInputDto, GetRecentLhdnDocumentsDto, LhdnDashboardStatsDto, LhdnDocumentDetailsDto, LhdnDocumentRawDto, LhdnMonthlyTrendDto, LhdnNotificationsResultDto, LhdnRecentDocumentDto, LhdnRecentDocumentsResultDto, LhdnStatusReportItemDto, LhdnStatusReportRequestDto, LhdnSuccessLogDto, LhdnVatReportDto, LhdnVatReportRequestDto, RejectEInvoiceDto, RejectLhdnDocumentByUuidDto, SearchLhdnDocumentsDto, SearchTaxpayerDto, SubmitEInvoiceDto, TaxpayerSearchResultDto, TaxpayerTinValidationResultDto, ValidateTaxpayerTinDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class EInvoiceService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  batchSubmit = (input: BatchSubmitEInvoiceDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BatchSubmitResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/batch-submit',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  cancel = (input: CancelEInvoiceDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, EInvoiceSubmissionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/cancel',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  consolidateInvoices = (input: ConsolidateInvoicesDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, string[]>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/consolidate-invoices',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  getConsolidationCandidates = (input: GetConsolidationCandidatesInputDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ConsolidationCandidateDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/consolidation-candidates',
      params: { companyId: input.companyId, fromDate: input.fromDate, toDate: input.toDate, maxAmount: input.maxAmount },
    },
      { apiName: this.apiName,...config });
  

  
  getConsolidations = (input: GetConsolidationsInputDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<EInvoiceConsolidationDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/consolidations',
      params: { companyId: input.companyId, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getDashboardStats = (companyId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnDashboardStatsDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/e-invoice/dashboard-stats/${companyId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: GetEInvoiceSubmissionListDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<EInvoiceSubmissionDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice',
      params: { companyId: input.companyId, status: input.status, sourceDocumentType: input.sourceDocumentType, filter: input.filter, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getMonthlyTrend = (companyId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnMonthlyTrendDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/e-invoice/monthly-trend/${companyId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getPurchaseStatusReport = (input: LhdnStatusReportRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnStatusReportItemDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/purchase-status-report',
      params: { companyId: input.companyId, fromDate: input.fromDate, toDate: input.toDate, status: input.status },
    },
      { apiName: this.apiName,...config });
  

  
  getSalesStatusReport = (input: LhdnStatusReportRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnStatusReportItemDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/sales-status-report',
      params: { companyId: input.companyId, fromDate: input.fromDate, toDate: input.toDate, status: input.status },
    },
      { apiName: this.apiName,...config });
  

  
  getStatus = (submissionId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, EInvoiceSubmissionDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/e-invoice/status/${submissionId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getSuccessLogs = (input: GetLhdnSuccessLogsInputDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<LhdnSuccessLogDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/success-logs',
      params: { companyId: input.companyId, sourceDocumentType: input.sourceDocumentType, searchFilter: input.searchFilter, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getVatReport = (input: LhdnVatReportRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnVatReportDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/vat-report',
      params: { companyId: input.companyId, fromDate: input.fromDate, toDate: input.toDate },
    },
      { apiName: this.apiName,...config });
  

  
  refreshStatus = (submissionId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, EInvoiceSubmissionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/e-invoice/refresh-status/${submissionId}`,
    },
      { apiName: this.apiName,...config });

  getRecentDocuments = (input: GetRecentLhdnDocumentsDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnRecentDocumentsResultDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/recent-documents',
      params: { pageNo: input.pageNo, pageSize: input.pageSize, direction: input.direction, status: input.status },
    },
      { apiName: this.apiName,...config });

  getDocumentRaw = (documentUuid: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnDocumentRawDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/document-raw',
      params: { documentUuid },
    },
      { apiName: this.apiName,...config });

  getDocumentDetails = (documentUuid: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnDocumentDetailsDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/document-details',
      params: { documentUuid },
    },
      { apiName: this.apiName,...config });

  getNotifications = (input: GetLhdnNotificationsDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnNotificationsResultDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/notifications',
      params: {
        dateFrom: input.dateFrom,
        dateTo: input.dateTo,
        type: input.type,
        language: input.language,
        status: input.status,
        channel: input.channel,
        pageNo: input.pageNo,
        pageSize: input.pageSize,
      },
    },
      { apiName: this.apiName,...config });

  reject = (input: RejectEInvoiceDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, EInvoiceSubmissionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/reject',
      body: input,
    },
      { apiName: this.apiName,...config });

  rejectDocumentByUuid = (input: RejectLhdnDocumentByUuidDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnRecentDocumentDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/reject-document-by-uuid',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  searchDocuments = (input: SearchLhdnDocumentsDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, LhdnRecentDocumentsResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/search-documents',
      body: input,
    },
      { apiName: this.apiName,...config });

  searchTaxpayer = (input: SearchTaxpayerDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, TaxpayerSearchResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/search-taxpayer',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  submit = (input: SubmitEInvoiceDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, EInvoiceSubmissionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/submit',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  submitConsolidated = (input: SubmitEInvoiceDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, EInvoiceSubmissionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/submit-consolidated',
      body: input,
    },
      { apiName: this.apiName,...config });

  validateTaxpayerTin = (input: ValidateTaxpayerTinDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, TaxpayerTinValidationResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/e-invoice/validate-taxpayer-tin',
      body: input,
    },
      { apiName: this.apiName,...config });
}
