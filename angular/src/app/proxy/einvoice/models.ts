import type { EntityDto, PagedAndSortedResultRequestDto } from '@abp/ng.core';

export interface BatchSubmitEInvoiceDto {
  companyId: string;
  sourceDocumentType: string;
  documentIds: string[];
}

export interface BatchSubmitItemResult {
  documentId?: string;
  documentNumber?: string;
  success?: boolean;
  errorMessage?: string | null;
  lhdnUuid?: string | null;
  status?: string | null;
}

export interface BatchSubmitResultDto {
  totalRequested?: number;
  succeededCount?: number;
  failedCount?: number;
  skippedCount?: number;
  results?: BatchSubmitItemResult[];
}

export interface CancelEInvoiceDto {
  submissionId: string;
  reason: string;
}

export interface RejectEInvoiceDto {
  submissionId: string;
  reason: string;
}

export interface GetEInvoiceSubmissionListDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  status?: string | null;
  sourceDocumentType?: string | null;
  filter?: string | null;
}

export interface ValidateTaxpayerTinDto {
  tin: string;
  idType: string;
  idValue: string;
}

export interface TaxpayerTinValidationResultDto {
  isValid?: boolean;
  statusCode?: number;
  tin?: string | null;
  idType?: string | null;
  idValue?: string | null;
  errorMessage?: string | null;
}

export interface GetRecentLhdnDocumentsDto {
  pageNo?: number;
  pageSize?: number;
  direction?: string | null;
  status?: string | null;
}

export interface LhdnRecentDocumentDto {
  uuid?: string | null;
  submissionUid?: string | null;
  longId?: string | null;
  internalId?: string | null;
  typeName?: string | null;
  issuerTin?: string | null;
  issuerName?: string | null;
  receiverId?: string | null;
  receiverName?: string | null;
  dateTimeIssued?: string | null;
  dateTimeReceived?: string | null;
  dateTimeValidated?: string | null;
  totalExcludingTax?: number | null;
  totalPayableAmount?: number | null;
  status?: string | null;
  direction?: string | null;
  documentStatusReason?: string | null;
  qrCodeUrl?: string | null;
}

export interface LhdnRecentDocumentsResultDto {
  isSuccess?: boolean;
  totalCount?: number;
  documents?: LhdnRecentDocumentDto[];
  errorMessage?: string | null;
}

export interface RejectLhdnDocumentByUuidDto {
  documentUuid: string;
  reason: string;
}

export interface LhdnDocumentRawDto {
  isSuccess?: boolean;
  uuid?: string | null;
  internalId?: string | null;
  status?: string | null;
  document?: string | null;
  rawJson?: string | null;
  errorMessage?: string | null;
}

export interface ConsolidateInvoicesDto {
  companyId: string;
  invoiceIds: string[];
}

export interface ConsolidationCandidateDto {
  invoiceId?: string;
  invoiceNumber?: string;
  issueDate?: string;
  customerId?: string;
  customerName?: string;
  grandTotal?: number;
  itemCount?: number;
  currencyCode?: string;
  isEligible?: boolean;
}

export interface EInvoiceConnectResultDto {
  isSuccess?: boolean;
  errorMessage?: string | null;
  tokenExpiresAt?: string | null;
}

export interface EInvoiceConnectionStatusDto {
  isConfigured?: boolean;
  isConnected?: boolean;
  isTokenExpired?: boolean;
  environment?: string;
  clientId?: string | null;
  tokenExpiresAt?: string | null;
  isCertificateConfigured?: boolean;
  documentVersion?: string;
}

export interface EInvoiceConsolidationDto extends EntityDto<string> {
  companyId?: string;
  consolidatedInvoiceId?: string;
  consolidatedInvoiceNumber?: string;
  consolidatedIssueDate?: string;
  consolidatedGrandTotal?: number;
  lhdnUuid?: string | null;
  lhdnSubmissionId?: string | null;
  lhdnSubmittedAt?: string | null;
  eInvoiceStatus?: string | null;
  qrCodeUrl?: string | null;
  originalInvoices?: ConsolidationCandidateDto[];
  creationTime?: string;
}

export interface EInvoiceSubmissionDto extends EntityDto<string> {
  companyId?: string;
  submissionUid?: string | null;
  documentUuid?: string | null;
  longId?: string | null;
  sourceDocumentType?: string;
  sourceDocumentId?: string;
  sourceDocumentNumber?: string | null;
  documentTypeCode?: string;
  status?: string;
  reason?: string | null;
  rawResponse?: string | null;
  qrCodeUrl?: string | null;
  submittedAt?: string | null;
  validatedAt?: string | null;
  cancelledAt?: string | null;
}

export interface GetConsolidationCandidatesInputDto {
  companyId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  maxAmount?: number | null;
}

export interface GetConsolidationsInputDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface GetLhdnSuccessLogsInputDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  sourceDocumentType?: string | null;
  searchFilter?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface LhdnDashboardStatsDto {
  salesValid?: number;
  salesInvalid?: number;
  salesSubmitted?: number;
  salesCancelled?: number;
  salesFailed?: number;
  salesNotSubmitted?: number;
  purchaseValid?: number;
  purchaseInvalid?: number;
  purchaseSubmitted?: number;
  purchaseCancelled?: number;
  purchaseFailed?: number;
  purchaseNotSubmitted?: number;
}

export interface LhdnMonthlyTrendDto {
  month?: string;
  valid?: number;
  invalid?: number;
  submitted?: number;
}

export interface LhdnStatusReportItemDto {
  invoiceId?: string;
  invoiceNumber?: string;
  postingDate?: string;
  partyName?: string;
  grandTotal?: number;
  taxAmount?: number;
  status?: string;
  documentUuid?: string | null;
  qrCodeUrl?: string | null;
  submittedAt?: string | null;
}

export interface LhdnStatusReportRequestDto {
  companyId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  status?: string | null;
}

export interface LhdnSuccessLogDto extends EntityDto<string> {
  companyId?: string;
  submissionId?: string;
  documentUuid?: string;
  longId?: string | null;
  sourceDocumentType?: string;
  sourceDocumentId?: string;
  sourceDocumentNumber?: string | null;
  documentTypeCode?: string;
  submittedAt?: string;
  validatedAt?: string | null;
  responseJson?: string | null;
  qrCodeUrl?: string | null;
  grandTotal?: number;
  currencyCode?: string;
}

export interface LhdnVatCategorySummaryDto {
  categoryCode?: string;
  categoryName?: string;
  amount?: number;
  adjustment?: number;
  vatAmount?: number;
}

export interface LhdnVatReportDto {
  salesCategories?: LhdnVatCategorySummaryDto[];
  purchaseCategories?: LhdnVatCategorySummaryDto[];
  totalSalesAmount?: number;
  totalSalesAdjustment?: number;
  totalSalesVat?: number;
  totalPurchaseAmount?: number;
  totalPurchaseAdjustment?: number;
  totalPurchaseVat?: number;
  netVatPayable?: number;
}

export interface LhdnVatReportRequestDto {
  companyId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface SaveEInvoiceCertificateDto {
  certificateBase64: string;
  certificatePassword?: string | null;
}

export interface SaveEInvoiceCredentialsDto {
  clientId: string;
  clientSecret?: string | null;
  environment: string;
  documentVersion?: string | null;
}

export interface SearchTaxpayerDto {
  idType?: string | null;
  idValue?: string | null;
  taxpayerName?: string | null;
  customerId?: string | null;
  supplierId?: string | null;
  companyId?: string | null;
  salesInvoiceId?: string | null;
  purchaseInvoiceId?: string | null;
}

export interface SearchLhdnDocumentsDto {
  uuid?: string | null;
  submissionDateFrom?: string | null;
  submissionDateTo?: string | null;
  issueDateFrom?: string | null;
  issueDateTo?: string | null;
  direction?: string | null;
  status?: string | null;
  documentType?: string | null;
  receiverId?: string | null;
  issuerId?: string | null;
  pageNo?: number;
  pageSize?: number;
}

export interface LhdnValidationStepDto {
  name?: string | null;
  status?: string | null;
  errorMessage?: string | null;
}

export interface LhdnDocumentDetailsDto {
  isSuccess?: boolean;
  uuid?: string | null;
  submissionUid?: string | null;
  longId?: string | null;
  internalId?: string | null;
  status?: string | null;
  documentStatusReason?: string | null;
  dateTimeIssued?: string | null;
  dateTimeValidated?: string | null;
  qrCodeUrl?: string | null;
  validationSteps?: LhdnValidationStepDto[];
  rawJson?: string | null;
  errorMessage?: string | null;
}

export interface GetLhdnNotificationsDto {
  dateFrom?: string | null;
  dateTo?: string | null;
  type?: string | null;
  language?: string | null;
  status?: string | null;
  channel?: string | null;
  pageNo?: number;
  pageSize?: number;
}

export interface LhdnNotificationDto {
  notificationId?: string | null;
  receiverName?: string | null;
  notificationDeliveryId?: string | null;
  creationDateTime?: string | null;
  receivedDateTime?: string | null;
  deliveredDateTime?: string | null;
  notificationSubject?: string | null;
  typeId?: string | null;
  typeName?: string | null;
  finalMessage?: string | null;
  address?: string | null;
  language?: string | null;
  status?: string | null;
}

export interface LhdnNotificationsResultDto {
  isSuccess?: boolean;
  hasNext?: boolean;
  notifications?: LhdnNotificationDto[];
  errorMessage?: string | null;
}

export interface SubmitEInvoiceDto {
  companyId: string;
  sourceDocumentType: string;
  sourceDocumentId: string;
  documentTypeCode?: string;
  isExplicitManualSubmission?: boolean;
}

export interface TaxpayerSearchResultDto {
  isSuccess?: boolean;
  errorMessage?: string | null;
  tin?: string | null;
  name?: string | null;
  idType?: string | null;
  idValue?: string | null;
  isPersisted?: boolean;
  persistedTarget?: string | null;
}
