import type { AuditedEntityDto, CreationAuditedEntityDto, EntityDto, FullAuditedEntityDto, PagedAndSortedResultRequestDto, PagedResultRequestDto } from '@abp/ng.core';
import type { AccountType } from './account-type.enum';
import type { AccountSubType } from './account-sub-type.enum';
import type { BankGuaranteeType } from './bank-guarantee-type.enum';
import type { DocumentStatus } from '../core/document-status.enum';
import type { BisectAlgorithm } from './bisect-algorithm.enum';
import type { ChequeSize } from './cheque-size.enum';
import type { PaymentType } from './payment-type.enum';
import type { FinancialReportDataSource } from './financial-report-data-source.enum';
import type { FinancialReportType } from './financial-report-type.enum';
import type { JournalEntryVoucherType } from './journal-entry-voucher-type.enum';
import type { PaymentOrderType } from './payment-order-type.enum';
import type { DeferredAccountingType } from './deferred-accounting-type.enum';
import type { UnreconcileVoucherType } from './unreconcile-voucher-type.enum';
import type { ShareTransferType } from './share-transfer-type.enum';
import type { ExchangeRateRevaluationStatus } from './exchange-rate-revaluation-status.enum';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';
import type { PaymentTaxChargeType } from './payment-tax-charge-type.enum';
import type { TaxAddDeduct } from './tax-add-deduct.enum';

export interface AccountCategoryDto {
  id?: string;
  name?: string;
  rootType?: string;
  description?: string | null;
}

export interface AccountClosingBalanceDto extends EntityDto<string> {
  accountId?: string;
  accountName?: string;
  accountCode?: string | null;
  closingDate?: string;
  period?: string;
  debit?: number;
  credit?: number;
  balance?: number;
  costCenterId?: string | null;
  costCenterName?: string | null;
  financeBook?: string | null;
}

export interface AccountDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  accountCode?: string;
  accountName?: string;
  accountType?: AccountType;
  accountSubType?: AccountSubType | null;
  parentAccountId?: string | null;
  isGroup?: boolean;
  currency?: string | null;
  description?: string | null;
  isFrozen?: boolean;
  isActive?: boolean;
  includeInGross?: boolean;
}

export interface AccountFilterRowDto {
  field?: string | null;
  operator?: string | null;
  value?: string | null;
  calculationFormula?: string | null;
}

export interface AccountTreeNodeDto extends EntityDto<string> {
  companyId?: string;
  accountCode?: string;
  accountName?: string;
  accountType?: AccountType;
  accountSubType?: AccountSubType | null;
  parentAccountId?: string | null;
  isGroup?: boolean;
  currency?: string | null;
  isFrozen?: boolean;
  isActive?: boolean;
  includeInGross?: boolean;
  balance?: number;
  children?: AccountTreeNodeDto[];
}

export interface AccountingDimensionDto extends EntityDto<string> {
  documentType?: string;
  label?: string;
  fieldName?: string;
  isEnabled?: boolean;
  isMandatory?: boolean;
  companyId?: string | null;
}

export interface AccountingDimensionFilterDto extends EntityDto<string> {
  accountingDimensionId?: string;
  accountId?: string;
  companyId?: string;
  isAllowList?: boolean;
  dimensionValueIds?: string;
}

export interface AccountingPeriodDto extends EntityDto<string> {
  companyId?: string;
  periodName?: string;
  startDate?: string;
  endDate?: string;
  isClosed?: boolean;
  isDisabled?: boolean;
}

export interface AccountsSettingsDto extends FullAuditedEntityDto<string> {
  unlinkPaymentOnCancellationOfInvoice?: boolean;
  unlinkAdvancePaymentOnCancellationOfOrder?: boolean;
  deleteLinkedLedgerEntries?: boolean;
  enableImmutableLedger?: boolean;
  checkSupplierInvoiceUniqueness?: boolean;
  automaticallyFetchPaymentTerms?: boolean;
  enableSubscription?: boolean;
  enableCommonPartyAccounting?: boolean;
  allowMultiCurrencyInvoicesAgainstSinglePartyAccount?: boolean;
  confirmBeforeResettingPostingDate?: boolean;
  bookStockExpenseGlEntries?: boolean;
  enableDiscountsAndMargin?: boolean;
  enableAccountingDimensions?: boolean;
  maintainSameInternalTransactionRate?: boolean;
  maintainSameRateAction?: string;
  roleToOverrideStopAction?: string | null;
  mergeSimilarAccountHeads?: boolean;
  bookDeferredEntriesBasedOn?: string;
  automaticallyProcessDeferredAccountingEntry?: boolean;
  bookDeferredEntriesViaJournalEntry?: boolean;
  submitJournalEntries?: boolean;
  determineAddressTaxCategoryFrom?: string;
  addTaxesFromItemTaxTemplate?: boolean;
  addTaxesFromTaxesAndChargesTemplate?: boolean;
  bookTaxDiscountLoss?: boolean;
  roundRowWiseTax?: boolean;
  allowStaleExchangeRates?: boolean;
  staleDays?: number;
  autoReconcilePayments?: boolean;
  autoReconciliationJobTrigger?: number;
  reconciliationQueueSize?: number;
  overBillingAllowance?: number;
  creditControllerRole?: string | null;
  enableOverdueBillingThreshold?: boolean;
  roleAllowedToBypassOverdueBilling?: string | null;
  bookAssetDepreciationEntryAutomatically?: boolean;
  calculateDeprUsingTotalDays?: boolean;
  defaultAgeingRange?: string;
  showBalanceInCoa?: boolean;
  enablePartyMatching?: boolean;
  enableFuzzyMatching?: boolean;
  transferMatchDays?: number;
  createPrInDraftStatus?: boolean;
}

export interface AgingBucketDto {
  current_0_30?: number;
  age_31_60?: number;
  age_61_90?: number;
  age_91_120?: number;
  age_120_Plus?: number;
  totalOutstanding?: number;
}

export interface AgingDetailEntryDto {
  partyId?: string;
  partyName?: string | null;
  partyGroupId?: string | null;
  partyGroupName?: string | null;
  documentId?: string;
  documentNumber?: string;
  postingDate?: string;
  dueDate?: string;
  outstandingAmount?: number;
  ageDays?: number;
  bucketLabel?: string;
  costCenterId?: string | null;
  costCenterName?: string | null;
}

export interface AgingPartySummaryDto {
  partyId?: string;
  partyName?: string | null;
  partyGroupId?: string | null;
  partyGroupName?: string | null;
  invoicedAmount?: number;
  paidAmount?: number;
  creditNoteAmount?: number;
  outstandingAmount?: number;
  advanceAmount?: number;
  notYetDueAmount?: number;
  bucketTotals?: number[];
  totalDue?: number;
  invoiceCount?: number;
}

export interface AgingReportDto {
  reportType?: string;
  asOfDate?: string;
  calculateAgeingWith?: string;
  ageingBasedOn?: string;
  bucketLabels?: string[];
  bucketTotals?: number[];
  notYetDueAmount?: number;
  totalOutstanding?: number;
  invoiceCount?: number;
  includeRevaluationJournals?: boolean;
  details?: AgingDetailEntryDto[];
  partySummaries?: AgingPartySummaryDto[];
}

export interface AgingReportRequestDto {
  companyId?: string;
  asOfDate?: string | null;
  calculateAgeingWith?: string | null;
  ageingBasedOn?: string | null;
  partyId?: string | null;
  partyGroupId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  includeRevaluationJournals?: boolean;
}

export interface AllocationSuggestionDto {
  invoiceId?: string;
  invoiceNumber?: string;
  invoiceType?: string;
  outstanding?: number;
  allocatedAmount?: number;
  dueDate?: string | null;
  isOverdue?: boolean;
}

export interface AutoAllocateRequestDto {
  partyType: string;
  partyId: string;
  companyId: string;
  paymentAmount: number;
  writeOffThreshold?: number | null;
}

export interface AutoAllocationResultDto {
  allocations?: AllocationSuggestionDto[];
  totalAllocated?: number;
  unallocatedAmount?: number;
  writeOffAmount?: number;
  invoiceCount?: number;
}

export interface AutoMatchResult {
  matchedCount?: number;
  partiallyReconciledCount?: number;
  unmatchedCount?: number;
}

export interface AutoMatchResultDto {
  matchedCount?: number;
  partiallyReconciledCount?: number;
  unmatchedCount?: number;
}

export interface BalanceSheetReportDto {
  asOfDate?: string;
  companyId?: string;
  assetRows?: BalanceSheetRowDto[];
  liabilityRows?: BalanceSheetRowDto[];
  equityRows?: BalanceSheetRowDto[];
  totalAssets?: number;
  totalLiabilities?: number;
  totalEquity?: number;
  provisionalProfitLoss?: number;
  unclosedFiscalYearsProfitLoss?: number;
  totalLiabilitiesAndEquity?: number;
}

export interface BalanceSheetRequestDto {
  companyId: string;
  asOfDate: string;
  financeBook?: string | null;
}

export interface BalanceSheetRowDto {
  accountId?: string;
  accountCode?: string;
  accountName?: string;
  accountType?: string;
  amount?: number;
  level?: number;
  isGroup?: boolean;
}

export interface BankAccountBalanceDto extends FullAuditedEntityDto<string> {
  bankAccountId?: string;
  bankAccountName?: string | null;
  companyId?: string | null;
  companyName?: string | null;
  date?: string;
  balance?: number;
}

export interface BankAccountDto extends EntityDto<string> {
  companyId?: string;
  accountName?: string;
  accountId?: string;
  bankName?: string;
  bankAccountNo?: string | null;
  iban?: string | null;
  swiftCode?: string | null;
  branchCode?: string | null;
  isCompanyAccount?: boolean;
  isDefault?: boolean;
  partyType?: string | null;
  partyId?: string | null;
  currencyCode?: string;
  isDisabled?: boolean;
  isCreditCard?: boolean;
  integrationId?: string | null;
  lastIntegrationDate?: string | null;
}

export interface BankAccountSubtypeDto extends FullAuditedEntityDto<string> {
  accountSubtypeName?: string;
  description?: string | null;
  isActive?: boolean;
}

export interface BankAccountTypeDto extends FullAuditedEntityDto<string> {
  accountTypeName?: string;
  description?: string | null;
  isActive?: boolean;
}

export interface BankClearanceDocRefDto {
  documentType: string;
  documentId: string;
}

export interface BankClearanceEntryDto {
  documentType?: string;
  documentId?: string;
  documentNumber?: string;
  postingDate?: string;
  debit?: number;
  credit?: number;
  referenceNumber?: string | null;
  clearanceDate?: string | null;
  againstAccount?: string | null;
  accountCurrency?: string | null;
  sourceDocumentId?: string | null;
  amount?: number;
}

export interface BankDto extends FullAuditedEntityDto<string> {
  bankName?: string;
  swiftNumber?: string | null;
  website?: string | null;
  isActive?: boolean;
}

export interface BankGuaranteeDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  bgType?: BankGuaranteeType;
  referenceDocType?: string | null;
  referenceDocId?: string | null;
  referenceDocName?: string | null;
  customerId?: string | null;
  customerName?: string | null;
  supplierId?: string | null;
  supplierName?: string | null;
  projectId?: string | null;
  projectName?: string | null;
  amount?: number;
  startDate?: string;
  validityDays?: number;
  endDate?: string | null;
  bank?: string | null;
  bankAccountId?: string | null;
  bankAccountNumber?: string | null;
  account?: string | null;
  iban?: string | null;
  branchCode?: string | null;
  swiftNumber?: string | null;
  bankGuaranteeNumber?: string | null;
  nameOfBeneficiary?: string | null;
  marginMoney?: number;
  charges?: number;
  fixedDepositNumber?: string | null;
  clausesAndConditions?: string | null;
  status?: DocumentStatus;
}

export interface BankGuaranteeVoucherDetailsDto {
  companyId?: string;
  referenceDocType?: string;
  referenceDocId?: string;
  referenceDocName?: string | null;
  amount?: number;
  customerId?: string | null;
  customerName?: string | null;
  supplierId?: string | null;
  supplierName?: string | null;
  projectId?: string | null;
  projectName?: string | null;
  suggestedBeneficiaryName?: string | null;
}

export interface BankPaymentFileResultDto {
  fileName?: string;
  fileContent?: string;
  mimeType?: string;
  totalRecords?: number;
  totalAmount?: number;
}

export interface BankReconciliationStatementDto {
  glBalance?: number;
  outstandingDeposits?: number;
  outstandingPayments?: number;
  netOutstanding?: number;
  amountsNotReflectedInSystem?: number;
  calculatedBankBalance?: number;
  unclearedEntries?: BankStatementEntryDto[];
  incorrectlyClearedEntries?: BankStatementEntryDto[];
  currencyCode?: string;
  reportDate?: string;
  bankAccountName?: string;
}

export interface BankReconciliationSummaryDto {
  totalTransactions?: number;
  reconciledCount?: number;
  unreconciledCount?: number;
  totalDeposits?: number;
  totalWithdrawals?: number;
  unreconciledBalance?: number;
}

export interface BankStatementEntryDto {
  postingDate?: string;
  documentType?: string;
  documentNumber?: string;
  documentId?: string;
  debit?: number;
  credit?: number;
  referenceNumber?: string | null;
  clearanceDate?: string | null;
  partyName?: string | null;
  accountCurrency?: string | null;
}

export interface BankStatementImportInput {
  companyId?: string;
  bankAccountId?: string;
  csvContent?: string;
  tenantId?: string | null;
  currencyCode?: string | null;
}

export interface BankStatementImportResult {
  importedCount?: number;
  skippedCount?: number;
  errors?: string[];
  success?: boolean;
}

export interface BankTransactionDto extends EntityDto<string> {
  companyId?: string;
  bankAccountId?: string;
  transactionDate?: string;
  description?: string;
  amount?: number;
  currencyCode?: string;
  referenceNumber?: string | null;
  isReconciled?: boolean;
  paymentEntryId?: string | null;
  journalEntryId?: string | null;
  matchedDocumentRef?: string | null;
  reconciledAt?: string | null;
}

export interface BankTransactionRuleDto extends EntityDto<string> {
  companyId?: string;
  ruleName?: string;
  priority?: number;
  isEnabled?: boolean;
  transactionType?: number;
  minAmount?: number | null;
  maxAmount?: number | null;
  classifyAs?: number;
  descriptionContains?: string | null;
}

export interface BatchPaymentInvoiceDto {
  invoiceId?: string;
  invoiceNumber?: string;
  invoiceType?: string;
  partyId?: string;
  issueDate?: string;
  dueDate?: string | null;
  grandTotal?: number;
  outstanding?: number;
  currencyCode?: string;
  exchangeRate?: number;
}

export interface BatchPaymentItemDto {
  partyId?: string;
  invoiceId?: string;
  invoiceType?: string;
  totalAmount?: number;
  outstanding?: number;
  amount?: number;
  exchangeRate?: number;
}

export interface BatchPaymentResultDto {
  successCount?: number;
  errorCount?: number;
  totalAmount?: number;
  errors?: string[];
  createdPaymentEntryIds?: string[];
}

export interface BatchStatementOfAccountsInput {
  companyId?: string;
  partyType?: string;
  fromDate?: string;
  toDate?: string;
  partyIds?: string[] | null;
  includeZeroBalance?: boolean;
  includeAging?: boolean;
}

export interface BatchStatementOfAccountsResultDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  statements?: PartyStatementSummaryDto[];
  totalOpeningBalance?: number;
  totalInvoiced?: number;
  totalPaid?: number;
  totalClosingBalance?: number;
  grandTotalAging?: AgingBucketDto | null;
}

export interface BisectAccountingStatementsDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  companyName?: string | null;
  fromDate?: string;
  toDate?: string;
  algorithm?: BisectAlgorithm;
  currentNodeId?: string | null;
  currentFromDate?: string | null;
  currentToDate?: string | null;
  plSummary?: number;
  bsSummary?: number;
  difference?: number;
  nodes?: BisectNodeDto[];
}

export interface BisectAccountingStatementsGetListInput extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface BisectNodeDto extends FullAuditedEntityDto<string> {
  bisectAccountingStatementsId?: string;
  parentNodeId?: string | null;
  leftChildId?: string | null;
  rightChildId?: string | null;
  periodFromDate?: string;
  periodToDate?: string;
  plSummary?: number;
  bsSummary?: number;
  difference?: number;
  isGenerated?: boolean;
}

export interface BudgetVarianceReportDto {
  companyId?: string;
  fiscalYearId?: string;
  fromDate?: string;
  toDate?: string;
  rows?: BudgetVarianceRowDto[];
  totalBudget?: number;
  totalActual?: number;
  totalVariance?: number;
  overBudgetCount?: number;
}

export interface BudgetVarianceRequestDto {
  companyId?: string;
  fiscalYearId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  costCenterId?: string | null;
  projectId?: string | null;
  budgetAgainst?: string | null;
  budgetAgainstId?: string | null;
  financeBook?: string | null;
}

export interface BudgetVarianceRowDto {
  accountId?: string;
  accountCode?: string;
  accountName?: string;
  accountType?: string;
  budgetAmount?: number;
  actualAmount?: number;
  variance?: number;
  variancePercent?: number;
  isOverBudget?: boolean;
}

export interface BulkClearanceResultDto {
  updatedCount?: number;
}

export interface CalculateCashierClosingTotalsRequestDto {
  date?: string;
  fromTime?: string;
  toTime?: string;
  userId?: string | null;
}

export interface CalculateCashierClosingTotalsResponseDto {
  outstandingAmount?: number;
  suggestedPayments?: CreateUpdateCashierClosingPaymentDto[];
}

export interface CalculateDiscountingDto {
  totalOutstanding?: number;
  annualDiscountRate?: number;
  daysToMaturity?: number;
}

export interface CandidatePaymentEntryDto {
  id?: string;
  entryNumber?: string;
  postingDate?: string;
  paymentType?: string;
  partyId?: string | null;
  partyType?: string | null;
  partyName?: string | null;
  paidAmount?: number;
  receivedAmount?: number;
  modeOfPayment?: string | null;
  paidToBankAccountId?: string | null;
  paidFromBankAccountId?: string | null;
}

export interface CandidatePaymentRequestDto {
  id?: string;
  referenceDoctype?: string;
  referenceId?: string;
  referenceNumber?: string | null;
  partyId?: string;
  partyType?: string;
  partyName?: string | null;
  grandTotal?: number;
  outstandingAmount?: number;
  currency?: string;
  bankAccountId?: string | null;
}

export interface CashFlowForecastDto {
  asOfDate?: string;
  forecastDays?: number;
  currentCashBalance?: number;
  totalExpectedInflows?: number;
  totalExpectedOutflows?: number;
  netCashFlow?: number;
  projectedClosingBalance?: number;
  periods?: CashFlowForecastPeriodDto[];
  upcomingInflows?: CashFlowForecastEntryDto[];
  upcomingOutflows?: CashFlowForecastEntryDto[];
  summary?: CashFlowForecastSummaryDto;
}

export interface CashFlowForecastEntryDto {
  documentId?: string;
  documentNumber?: string;
  documentType?: string;
  partyName?: string;
  dueDate?: string;
  amount?: number;
  daysUntilDue?: number;
  isOverdue?: boolean;
}

export interface CashFlowForecastPeriodDto {
  label?: string;
  periodStart?: string;
  periodEnd?: string;
  inflows?: number;
  outflows?: number;
  netFlow?: number;
  cumulativeBalance?: number;
}

export interface CashFlowForecastRequestDto {
  companyId?: string;
  asOfDate?: string | null;
  forecastDays?: number;
}

export interface CashFlowForecastSummaryDto {
  overdueReceivablesCount?: number;
  overdueReceivablesAmount?: number;
  overduePayablesCount?: number;
  overduePayablesAmount?: number;
  cashRunwayDays?: number;
  projectedCashCrunchDate?: string | null;
}

export interface CashFlowLineItem {
  label?: string;
  amount?: number;
}

export interface CashFlowPeriodColumnDto {
  key?: string;
  label?: string;
  fromDate?: string;
  toDate?: string;
  effectiveStartDate?: string;
  operatingTotal?: number;
  investingTotal?: number;
  financingTotal?: number;
  netCashChange?: number;
  openingCashBalance?: number;
  closingCashBalance?: number;
}

export interface CashFlowRequestDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  periodicity?: string | null;
  accumulatedValues?: boolean;
  showOpeningAndClosingBalance?: boolean;
}

export interface CashFlowStatementDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  operatingActivities?: CashFlowLineItem[];
  operatingTotal?: number;
  investingActivities?: CashFlowLineItem[];
  investingTotal?: number;
  financingActivities?: CashFlowLineItem[];
  financingTotal?: number;
  netCashChange?: number;
  openingCashBalance?: number;
  closingCashBalance?: number;
  periods?: CashFlowPeriodColumnDto[];
}

export interface CashierClosingDto extends FullAuditedEntityDto<string> {
  closingNumber?: string;
  userId?: string;
  userName?: string;
  date?: string;
  fromTime?: string;
  toTime?: string;
  expense?: number;
  custody?: number;
  returns?: number;
  outstandingAmount?: number;
  netAmount?: number;
  isSubmitted?: boolean;
  payments?: CashierClosingPaymentDto[];
}

export interface CashierClosingGetListInput extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  userId?: string | null;
}

export interface CashierClosingPaymentDto extends CreationAuditedEntityDto<string> {
  cashierClosingId?: string;
  modeOfPayment?: string;
  amount?: number;
}

export interface ChequePrintPreviewDto {
  htmlContent?: string;
}

export interface ChequePrintTemplateDto extends FullAuditedEntityDto<string> {
  bankName?: string;
  chequeSize?: ChequeSize;
  startingPositionFromTopEdge?: number;
  chequeWidth?: number;
  chequeHeight?: number;
  scannedCheque?: string | null;
  isAccountPayable?: boolean;
  accPayDistFromTopEdge?: number;
  accPayDistFromLeftEdge?: number;
  messageToShow?: string | null;
  dateDistFromTopEdge?: number;
  dateDistFromLeftEdge?: number;
  payerNameFromTopEdge?: number;
  payerNameFromLeftEdge?: number;
  amtInWordsFromTopEdge?: number;
  amtInWordsFromLeftEdge?: number;
  amtInWordWidth?: number;
  amtInWordsLineSpacing?: number;
  amtInFiguresFromTopEdge?: number;
  amtInFiguresFromLeftEdge?: number;
  accNoDistFromTopEdge?: number;
  accNoDistFromLeftEdge?: number;
  signatoryFromTopEdge?: number;
  signatoryFromLeftEdge?: number;
  hasPrintFormat?: boolean;
}

export interface ClosingBalanceStatusDto {
  latestPeriod?: string | null;
  latestClosingDate?: string | null;
  totalBalances?: number;
  totalDebit?: number;
  totalCredit?: number;
  isBalanced?: boolean;
}

export interface CoaImportResultDto {
  accountsCreated?: number;
  companyId?: string;
}

export interface CoaTemplateRowDto {
  accountCode?: string;
  accountName?: string;
  accountType?: AccountType;
  isGroup?: boolean;
  parentCode?: string | null;
  subType?: AccountSubType | null;
}

export interface CompanyReferenceDto {
  id?: string;
  name?: string;
}

export interface ConsolidatedCompanyColumnDto {
  companyId?: string;
  companyName?: string;
  currencyCode?: string;
  isGroup?: boolean;
}

export interface ConsolidatedFinancialStatementDto {
  rootCompanyId?: string;
  reportType?: string;
  presentationCurrency?: string;
  fromDate?: string;
  toDate?: string;
  accumulatedInGroupCompany?: boolean;
  companyColumns?: ConsolidatedCompanyColumnDto[];
  rows?: ConsolidatedStatementRowDto[];
  summary?: ConsolidatedStatementSummaryItemDto[];
}

export interface ConsolidatedFinancialStatementRequestDto {
  companyId: string;
  reportType?: string;
  fromDate: string;
  toDate: string;
  presentationCurrency?: string | null;
  financeBook?: string | null;
  includeDefaultBookEntries?: boolean;
  accumulatedInGroupCompany?: boolean;
  showZeroValues?: boolean;
}

export interface ConsolidatedStatementRowDto {
  accountKey?: string;
  accountCode?: string;
  accountName?: string;
  section?: string;
  isGroup?: boolean;
  isTotalRow?: boolean;
  level?: number;
  companyAmounts?: Record<string, number>;
  total?: number;
}

export interface ConsolidatedStatementSummaryItemDto {
  label?: string;
  value?: number;
  currencyCode?: string;
}

export interface CostCenterAllocationDto extends EntityDto<string> {
  companyId?: string;
  mainCostCenterId?: string;
  validFrom?: string;
  isActive?: boolean;
  entries?: CostCenterAllocationEntryDto[];
}

export interface CostCenterAllocationEntryDto {
  id?: string;
  childCostCenterId?: string;
  percentage?: number;
}

export interface CostCenterDto extends AuditedEntityDto<string> {
  name?: string;
  costCenterNumber?: string | null;
  companyId?: string;
  isGroup?: boolean;
  parentId?: string | null;
  isActive?: boolean;
}

export interface CostCenterPLRowDto {
  costCenterId?: string;
  costCenterName?: string;
  revenue?: number;
  expense?: number;
  netProfit?: number;
  profitMargin?: number;
}

export interface CostCenterTreeNodeDto extends EntityDto<string> {
  companyId?: string;
  name?: string;
  costCenterNumber?: string | null;
  isGroup?: boolean;
  parentId?: string | null;
  isActive?: boolean;
  children?: CostCenterTreeNodeDto[];
}

export interface CreateAccountCategoryDto {
  name?: string;
  rootType?: string;
  description?: string | null;
}

export interface CreateAccountingDimensionDto {
  documentType: string;
  label: string;
  isMandatory?: boolean;
  companyId?: string | null;
}

export interface CreateBankTransactionRuleDto {
  companyId?: string;
  ruleName?: string;
  transactionType?: number;
  minAmount?: number | null;
  maxAmount?: number | null;
  classifyAs?: number;
  descriptionContains?: string | null;
}

export interface CreateBatchPaymentDto {
  companyId: string;
  paymentType?: PaymentType;
  partyType?: string;
  paidFromAccountId: string;
  paidToAccountId: string;
  modeOfPaymentId?: string | null;
  postingDate?: string | null;
  groupByParty?: boolean;
  items: BatchPaymentItemDto[];
}

export interface CreateBisectAccountingStatementsDto {
  companyId: string;
  fromDate: string;
  toDate: string;
  algorithm?: BisectAlgorithm;
}

export interface CreateCashierClosingDto {
  date: string;
  fromTime: string;
  toTime: string;
  expense?: number;
  custody?: number;
  returns?: number;
  payments?: CreateUpdateCashierClosingPaymentDto[];
}

export interface CreateCostCenterAllocationDto {
  companyId?: string;
  mainCostCenterId?: string;
  validFrom?: string;
  entries?: CreateCostCenterAllocationEntryDto[];
}

export interface CreateCostCenterAllocationEntryDto {
  childCostCenterId?: string;
  percentage?: number;
}

export interface CreateCostCenterDto {
  companyId: string;
  name: string;
  costCenterNumber?: string | null;
  isGroup?: boolean;
  parentId?: string | null;
}

export interface CreateCurrencyExchangeDto {
  fromCurrency?: string;
  toCurrency?: string;
  exchangeRate?: number;
  date?: string;
}

export interface CreateDimensionFilterDto {
  accountingDimensionId?: string;
  accountId?: string;
  companyId?: string;
  isAllowList?: boolean;
  dimensionValueIds?: string | null;
}

export interface CreateFinanceBookDto {
  companyId?: string;
  name?: string;
  isDefault?: boolean;
  description?: string | null;
}

export interface CreateFinancialReportRowDto {
  label?: string;
  dataSource?: FinancialReportDataSource;
  sortOrder?: number;
  referenceCode?: string | null;
  calculationFormula?: string | null;
  accountCategoryFilter?: string | null;
  customApiPath?: string | null;
  hideWhenEmpty?: boolean;
  isBold?: boolean;
  indentLevel?: number;
  signMultiplier?: number;
}

export interface CreateFinancialReportTemplateDto {
  name?: string;
  reportType?: FinancialReportType;
  companyId?: string | null;
  description?: string | null;
  rows?: CreateFinancialReportRowDto[];
}

export interface CreateFiscalYearDto {
  companyId?: string;
  name?: string;
  startDate?: string;
  endDate?: string;
  isShortYear?: boolean;
}

export interface CreateInternalTransferDto {
  bankTransactionId: string;
  targetBankAccountGlId: string;
  companyId: string;
  mirrorTransactionId?: string | null;
}

export interface CreateInvoiceDiscountingDto {
  companyId?: string;
  postingDate?: string;
  shortTermLoanAccountId?: string;
  shortTermLoanAccountName?: string | null;
  bankAccountId?: string;
  bankAccountName?: string | null;
  bankChargesAccountId?: string;
  bankChargesAccountName?: string | null;
  accountsReceivableCreditAccountId?: string;
  accountsReceivableCreditAccountName?: string | null;
  accountsReceivableDiscountedAccountId?: string;
  accountsReceivableDiscountedAccountName?: string | null;
  accountsReceivableUnpaidAccountId?: string;
  accountsReceivableUnpaidAccountName?: string | null;
  invoices?: CreateInvoiceDiscountingInvoiceDto[];
}

export interface CreateInvoiceDiscountingInvoiceDto {
  salesInvoiceId?: string;
  outstandingAmount?: number;
}

export interface CreateJEFromTransactionDto {
  bankTransactionId: string;
  companyId: string;
  secondAccountId: string;
  voucherType?: JournalEntryVoucherType;
  partyType?: string | null;
  partyId?: string | null;
  costCenterId?: string | null;
  narration?: string | null;
}

export interface CreateJournalEntryDto {
  companyId: string;
  fiscalYearId: string;
  postingDate: string;
  voucherType?: JournalEntryVoucherType;
  referenceType?: string | null;
  referenceId?: string | null;
  referenceNumber?: string | null;
  narration?: string | null;
  isMultiCurrency?: boolean;
  lines: CreateJournalEntryLineDto[];
}

export interface CreateJournalEntryLineDto {
  accountId: string;
  amount?: number;
  amountInAccountCurrency?: number | null;
  exchangeRate?: number | null;
  isDebit: boolean;
  description?: string | null;
  partyId?: string | null;
  partyType?: string | null;
  costCenterId?: string | null;
  projectId?: string | null;
}

export interface CreateJournalEntryTemplateLineDto {
  accountId: string;
  isDebit?: boolean;
  defaultAmount?: number;
  partyType?: string | null;
  description?: string | null;
}

export interface CreateOpeningInvoicesDto {
  companyId: string;
  postingDate: string;
  currency?: string | null;
  invoices: OpeningInvoiceLineDto[];
}

export interface CreateOpeningJournalEntryDto {
  companyId: string;
  postingDate: string;
  lines: OpeningJournalLineDto[];
  remarks?: string | null;
}

export interface CreatePEFromTransactionDto {
  bankTransactionId: string;
  companyId: string;
  partyType: string;
  partyId: string;
  bankAccountId: string;
  partyAccountId: string;
  againstInvoiceId?: string | null;
  modeOfPaymentId?: string | null;
}

export interface CreatePartyLinkDto {
  primaryPartyType?: string;
  primaryPartyId?: string;
  secondaryPartyType?: string;
  secondaryPartyId?: string;
}

export interface CreatePaymentEntryDto {
  companyId: string;
  paymentType: PaymentType;
  postingDate: string;
  paidAmount: number;
  receivedAmount?: number | null;
  paidFromAccountId: string;
  paidToAccountId: string;
  paidFromBankAccountId?: string | null;
  paidToBankAccountId?: string | null;
  paidFromAccountCurrency?: string | null;
  paidFromAccountType?: string | null;
  paidToAccountCurrency?: string | null;
  paidToAccountType?: string | null;
  modeOfPayment?: string | null;
  partyType?: string | null;
  partyId?: string | null;
  costCenterId?: string | null;
  projectId?: string | null;
  referenceNumber?: string | null;
  referenceDate?: string | null;
  notes?: string | null;
  remarks?: string | null;
  againstInvoiceId?: string | null;
  againstInvoiceType?: string | null;
  references?: PaymentReferenceDto[] | null;
  againstOrderId?: string | null;
  againstOrderType?: string | null;
  paymentRequestId?: string | null;
  exchangeRate?: number;
  sourceExchangeRate?: number;
  targetExchangeRate?: number;
  paymentCurrency?: string | null;
  taxes?: PaymentEntryTaxDto[] | null;
}

export interface CreatePaymentOrderDto {
  companyId: string;
  paymentOrderType?: PaymentOrderType;
  postingDate?: string;
  partyId?: string | null;
  companyBankAccountId: string;
  references?: CreatePaymentOrderReferenceDto[];
}

export interface CreatePaymentOrderReferenceDto {
  referenceType: string;
  referenceId: string;
  amount?: number;
  supplierId?: string | null;
  modeOfPayment?: string | null;
  bankAccountId: string;
  paymentReference?: string | null;
}

export interface CreatePaymentRequestDto {
  companyId?: string;
  paymentRequestType?: string;
  referenceDoctype?: string;
  referenceId?: string;
  partyId?: string;
  partyType?: string;
  partyName?: string | null;
  grandTotal?: number;
  currency?: string;
  isASubscription?: boolean;
  subscriptionId?: string | null;
  emailTo?: string | null;
  subject?: string | null;
  bankAccountId?: string | null;
  paymentGateway?: string | null;
  paymentUrl?: string | null;
  message?: string | null;
  muteEmail?: boolean;
}

export interface CreatePaymentTermDto {
  invoicePortion?: number;
  creditDays?: number;
  description?: string | null;
  modeOfPaymentId?: string | null;
}

export interface CreatePeriodClosingVoucherDto {
  companyId?: string;
  fiscalYearId?: string;
  postingDate?: string;
  transactionDate?: string;
  closingAccountId?: string;
  remarks?: string | null;
}

export interface CreateProcessDeferredAccountingDto {
  companyId: string;
  type: DeferredAccountingType;
  accountId?: string | null;
  postingDate: string;
  startDate: string;
  endDate: string;
}

export interface CreateProcessPaymentReconciliationDto {
  companyId?: string;
  partyType?: string;
  partyId?: string;
  receivablePayableAccountId?: string;
  defaultAdvanceAccountId?: string | null;
}

export interface CreateRepostAccountingLedgerDto {
  companyId?: string;
  vouchers?: RepostAccountingLedgerVoucherInputDto[];
}

export interface CreateRevaluationDto {
  companyId: string;
  postingDate: string;
  roundingLossAllowance?: number;
  rates?: RevaluationRateDto[];
}

export interface CreateUnreconcilePaymentDto {
  companyId: string;
  voucherType?: UnreconcileVoucherType;
  voucherId: string;
}

export interface CreateUpdateAccountDto {
  companyId: string;
  accountCode: string;
  accountName: string;
  accountType: AccountType;
  accountSubType?: AccountSubType | null;
  parentAccountId?: string | null;
  isGroup?: boolean;
  currency?: string | null;
  description?: string | null;
  isFrozen?: boolean;
  isActive?: boolean;
  includeInGross?: boolean;
}

export interface CreateUpdateBankAccountBalanceDto {
  bankAccountId: string;
  date: string;
  balance: number;
}

export interface CreateUpdateBankAccountDto {
  companyId?: string;
  accountName?: string;
  accountId?: string;
  bankName?: string;
  bankAccountNo?: string | null;
  iban?: string | null;
  swiftCode?: string | null;
  branchCode?: string | null;
  isCompanyAccount?: boolean;
  partyType?: string | null;
  partyId?: string | null;
  currencyCode?: string;
  isCreditCard?: boolean;
}

export interface CreateUpdateBankAccountSubtypeDto {
  accountSubtypeName: string;
  description?: string | null;
  isActive?: boolean;
}

export interface CreateUpdateBankAccountTypeDto {
  accountTypeName: string;
  description?: string | null;
  isActive?: boolean;
}

export interface CreateUpdateBankDto {
  bankName: string;
  swiftNumber?: string | null;
  website?: string | null;
  isActive?: boolean;
}

export interface CreateUpdateBankGuaranteeDto {
  companyId: string;
  bgType: BankGuaranteeType;
  referenceDocType?: string | null;
  referenceDocId?: string | null;
  referenceDocName?: string | null;
  customerId?: string | null;
  customerName?: string | null;
  supplierId?: string | null;
  supplierName?: string | null;
  projectId?: string | null;
  projectName?: string | null;
  amount?: number;
  startDate: string;
  validityDays?: number;
  bank?: string | null;
  bankAccountId?: string | null;
  bankAccountNumber?: string | null;
  account?: string | null;
  iban?: string | null;
  branchCode?: string | null;
  swiftNumber?: string | null;
  bankGuaranteeNumber?: string | null;
  nameOfBeneficiary?: string | null;
  marginMoney?: number;
  charges?: number;
  fixedDepositNumber?: string | null;
  clausesAndConditions?: string | null;
}

export interface CreateUpdateCashierClosingPaymentDto {
  modeOfPayment: string;
  amount?: number;
}

export interface CreateUpdateChequePrintTemplateDto {
  bankName: string;
  chequeSize?: ChequeSize;
  startingPositionFromTopEdge?: number;
  chequeWidth?: number;
  chequeHeight?: number;
  scannedCheque?: string | null;
  isAccountPayable?: boolean;
  accPayDistFromTopEdge?: number;
  accPayDistFromLeftEdge?: number;
  messageToShow?: string | null;
  dateDistFromTopEdge?: number;
  dateDistFromLeftEdge?: number;
  payerNameFromTopEdge?: number;
  payerNameFromLeftEdge?: number;
  amtInWordsFromTopEdge?: number;
  amtInWordsFromLeftEdge?: number;
  amtInWordWidth?: number;
  amtInWordsLineSpacing?: number;
  amtInFiguresFromTopEdge?: number;
  amtInFiguresFromLeftEdge?: number;
  accNoDistFromTopEdge?: number;
  accNoDistFromLeftEdge?: number;
  signatoryFromTopEdge?: number;
  signatoryFromLeftEdge?: number;
  hasPrintFormat?: boolean;
}

export interface CreateUpdateCurrencyExchangeSettingsDetailDto {
  key: string;
  value: string;
}

export interface CreateUpdateCurrencyExchangeSettingsResultDto {
  key: string;
}

export interface CreateUpdateJournalEntryTemplateDto {
  companyId: string;
  templateName: string;
  voucherType?: JournalEntryVoucherType;
  isActive?: boolean;
  lines?: CreateJournalEntryTemplateLineDto[];
}

export interface CreateUpdateModeOfPaymentDto {
  name?: string;
  type?: string;
  isActive?: boolean;
  defaultAccountId?: string | null;
  companyId?: string | null;
}

export interface CreateUpdateMonthlyDistributionDto {
  distributionName?: string;
  fiscalYearId?: string | null;
  percentages?: MonthlyDistributionPercentageDto[];
}

export interface CreateUpdatePaymentTermsTemplateDto {
  name?: string;
  terms?: CreatePaymentTermDto[];
}

export interface CreateUpdateShareTransferDto {
  companyId?: string;
  transferType?: ShareTransferType;
  date?: string;
  fromShareholderId?: string | null;
  toShareholderId?: string | null;
  shareTypeId?: string;
  fromNo?: number;
  toNo?: number;
  rate?: number;
  equityOrLiabilityAccountId?: string;
  assetAccountId?: string | null;
  remarks?: string | null;
}

export interface CreateUpdateShareTypeDto {
  title?: string;
  description?: string | null;
}

export interface CreateUpdateShareholderDto {
  companyId?: string;
  title?: string;
  folioNo?: string | null;
}

export interface CurrencyExchangeDto extends EntityDto<string> {
  fromCurrency?: string;
  toCurrency?: string;
  exchangeRate?: number;
  date?: string;
}

export interface CurrencyExchangeSettingsDetailDto extends CreationAuditedEntityDto<string> {
  settingsId?: string;
  key?: string;
  value?: string;
}

export interface CurrencyExchangeSettingsDto extends FullAuditedEntityDto<string> {
  serviceProvider?: string;
  apiEndpoint?: string;
  accessKey?: string | null;
  url?: string | null;
  useHttp?: boolean;
  disabled?: boolean;
  reqParams?: CurrencyExchangeSettingsDetailDto[];
  resultKeys?: CurrencyExchangeSettingsResultDto[];
}

export interface CurrencyExchangeSettingsResultDto extends CreationAuditedEntityDto<string> {
  settingsId?: string;
  key?: string;
}

export interface DayBookReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  voucherType?: string | null;
  detailed?: boolean;
  showRemarks?: boolean;
  rows?: DayBookRowDto[];
  voucherCount?: number;
  totalDebit?: number;
  totalCredit?: number;
}

export interface DayBookRequestDto {
  companyId: string;
  fromDate: string;
  toDate: string;
  voucherType?: string | null;
  detailed?: boolean;
  showRemarks?: boolean;
  financeBook?: string | null;
  includeDefaultBookEntries?: boolean;
}

export interface DayBookRowDto {
  voucherKey?: string;
  parentVoucherKey?: string | null;
  indent?: number;
  postingDate?: string | null;
  particulars?: string;
  voucherType?: string | null;
  voucherId?: string | null;
  voucherNo?: string | null;
  account?: string | null;
  debit?: number | null;
  credit?: number | null;
  remarks?: string | null;
}

export interface DeferredAccountingPreviewDto {
  companyId?: string;
  type?: DeferredAccountingType;
  startDate?: string;
  endDate?: string;
  items?: DeferredAccountingPreviewItemDto[];
  totalAmountToRecognize?: number;
  totalInvoicesCount?: number;
}

export interface DeferredAccountingPreviewItemDto {
  invoiceId?: string;
  invoiceNumber?: string;
  itemId?: string;
  itemDescription?: string;
  serviceStartDate?: string;
  serviceEndDate?: string;
  totalAmount?: number;
  amountToRecognize?: number;
  deferredAccountId?: string;
  postingDate?: string;
}

export interface DeferredReportPeriodDto {
  key?: string;
  label?: string;
  fromDate?: string;
  toDate?: string;
  actualTotal?: number;
  expectedTotal?: number;
}

export interface DeferredRevenueAndExpenseReportDto {
  companyId?: string;
  currencyCode?: string;
  type?: string;
  periodicity?: string;
  periodStartDate?: string;
  periodEndDate?: string;
  withUpcomingPostings?: boolean;
  periods?: DeferredReportPeriodDto[];
  rows?: DeferredRevenueAndExpenseRowDto[];
}

export interface DeferredRevenueAndExpenseRequestDto {
  companyId?: string;
  filterBasedOn?: string;
  fromFiscalYearId?: string | null;
  toFiscalYearId?: string | null;
  periodStartDate?: string | null;
  periodEndDate?: string | null;
  periodicity?: string;
  type?: string;
  withUpcomingPostings?: boolean;
}

export interface DeferredRevenueAndExpenseRowDto {
  invoiceId?: string | null;
  name?: string;
  isTotalRow?: boolean;
  indent?: number;
  serviceStartDate?: string | null;
  serviceEndDate?: string | null;
  amount?: number;
  periodValues?: number[];
  actualPeriodValues?: number[];
}

export interface DimensionColumnDto {
  dimensionId?: string;
  dimensionName?: string;
}

export interface DimensionWiseAccountBalanceRowDto {
  accountId?: string;
  accountCode?: string;
  accountName?: string;
  parentAccountId?: string | null;
  isGroup?: boolean;
  level?: number;
  dimensionBalances?: number[];
  total?: number;
}

export interface DimensionWiseAccountsBalanceReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  dimension?: string;
  currencyCode?: string;
  dimensions?: DimensionColumnDto[];
  rows?: DimensionWiseAccountBalanceRowDto[];
  dimensionTotals?: number[];
  grandTotal?: number;
}

export interface DimensionWiseAccountsBalanceRequestDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  dimension?: string;
  financeBook?: string | null;
  includeDefaultBookEntries?: boolean;
  showZeroValues?: boolean;
}

export interface DisburseInvoiceDiscountingDto {
  bankCharges?: number;
  disbursementDate?: string | null;
}

export interface DiscountingCalculationResultDto {
  discountCharge?: number;
  disbursementAmount?: number;
  effectiveRate?: number;
}

export interface EvaluateRulesDto {
  companyId?: string;
  forceReEvaluate?: boolean;
}

export interface ExchangeRateResultDto {
  rate?: number;
  fromCurrency?: string;
  toCurrency?: string;
  rateDate?: string | null;
}

export interface ExchangeRateRevaluationDetailDto extends ExchangeRateRevaluationDto {
  unrealizedAccountId?: string;
  unrealizedAccountName?: string | null;
  accounts?: RevaluationAccountDto[];
  journals?: RevaluationJournalDto[];
}

export interface ExchangeRateRevaluationDto extends EntityDto<string> {
  companyId?: string;
  postingDate?: string;
  roundingLossAllowance?: number;
  gainLossBooked?: number;
  gainLossUnbooked?: number;
  totalGainLoss?: number;
  companyCurrency?: string;
  status?: ExchangeRateRevaluationStatus;
  entryCount?: number;
  journalsCreated?: boolean;
  journalsPosted?: boolean;
  reversalsPosted?: boolean;
}

export interface ExcludedInvoiceDto {
  invoiceId?: string;
  invoiceNumber?: string | null;
  reason?: string;
}

export interface ExecuteReportDto {
  templateId?: string;
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  financeBook?: string | null;
}

export interface FilteredAccountDto {
  id?: string;
  accountCode?: string;
  accountName?: string;
  accountType?: string;
  rootType?: string;
  accountCategory?: string | null;
  currency?: string;
  isGroup?: boolean;
}

export interface FinanceBookDto extends EntityDto<string> {
  companyId?: string;
  name?: string;
  isDefault?: boolean;
  description?: string | null;
}

export interface FinancialRatioRowDto {
  category?: string;
  ratioName?: string;
  value?: number | null;
  previousValue?: number | null;
  changePercentage?: number | null;
  formula?: string;
  description?: string;
  unit?: string;
}

export interface FinancialRatiosReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  previousFromDate?: string | null;
  previousToDate?: string | null;
  rows?: FinancialRatioRowDto[];
}

export interface FinancialRatiosRequestDto {
  companyId: string;
  fromDate: string;
  toDate: string;
  includeComparison?: boolean;
}

export interface FinancialReportResultDto {
  templateName?: string;
  reportType?: string;
  fromDate?: string;
  toDate?: string;
  grandTotal?: number;
  rows?: FinancialReportResultRowDto[];
}

export interface FinancialReportResultRowDto {
  label?: string;
  value?: number;
  indentLevel?: number;
  isBold?: boolean;
  referenceCode?: string | null;
  dataSource?: string;
}

export interface FinancialReportRowDto {
  id?: string;
  label?: string;
  dataSource?: FinancialReportDataSource;
  sortOrder?: number;
  referenceCode?: string | null;
  calculationFormula?: string | null;
  accountCategoryFilter?: string | null;
  customApiPath?: string | null;
  hideWhenEmpty?: boolean;
  isBold?: boolean;
  indentLevel?: number;
  signMultiplier?: number;
}

export interface FinancialReportTemplateDto extends EntityDto<string> {
  name?: string;
  reportType?: FinancialReportType;
  companyId?: string | null;
  isStandard?: boolean;
  isEnabled?: boolean;
  description?: string | null;
  rows?: FinancialReportRowDto[];
}

export interface FiscalYearDto extends EntityDto<string> {
  companyId?: string;
  name?: string;
  startDate?: string;
  endDate?: string;
  isClosed?: boolean;
  isShortYear?: boolean;
}

export interface FreezeAccountingPeriodDto {
  companyId?: string;
  freezeUpTo?: string;
}

export interface GeneralLedgerFilterDto {
  companyId?: string;
  accountId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  partyType?: string | null;
  partyId?: string | null;
  voucherNumber?: string | null;
  costCenterId?: string | null;
  projectId?: string | null;
  includeUnassignedCostCenter?: boolean;
  includeUnassignedProject?: boolean;
  convertAtReportingDateRate?: boolean;
  presentationCurrency?: string | null;
  showAmountInCompanyCurrency?: boolean;
  financeBook?: string | null;
}

export interface GeneralLedgerLineDto {
  id?: string;
  postingDate?: string;
  accountCode?: string | null;
  accountName?: string | null;
  voucherType?: string | null;
  voucherId?: string | null;
  voucherNumber?: string | null;
  debitAmount?: number;
  creditAmount?: number;
  balance?: number;
  partyType?: string | null;
  partyName?: string | null;
  costCenterName?: string | null;
  description?: string | null;
  presentationCurrency?: string | null;
  amountInAccountCurrency?: number | null;
  accountCurrency?: string | null;
  isTotalRow?: boolean;
}

export interface GeneralLedgerReportDto {
  entries?: GeneralLedgerLineDto[];
  openingBalance?: number;
  totalDebit?: number;
  totalCredit?: number;
  balance?: number;
  count?: number;
  presentationCurrency?: string | null;
}

export interface GeneralPaymentLedgerComparisonReportDto {
  companyId?: string;
  periodStartDate?: string | null;
  periodEndDate?: string | null;
  rows?: GeneralPaymentLedgerComparisonRowDto[];
  totalGLBalance?: number;
  totalPLBalance?: number;
  totalDifference?: number;
}

export interface GeneralPaymentLedgerComparisonRequestDto {
  companyId: string;
  periodStartDate?: string | null;
  periodEndDate?: string | null;
  accountId?: string | null;
  voucherType?: string | null;
  voucherNo?: string | null;
  partyType?: string | null;
  partyId?: string | null;
}

export interface GeneralPaymentLedgerComparisonRowDto {
  companyId?: string;
  accountId?: string;
  accountCode?: string;
  accountName?: string;
  voucherType?: string;
  voucherId?: string;
  voucherNo?: string;
  partyType?: string;
  partyId?: string;
  partyName?: string | null;
  againstVoucherType?: string;
  againstVoucherId?: string;
  againstVoucherNo?: string;
  glBalance?: number;
  plBalance?: number;
  difference?: number;
}

export interface GenerateBankFileInput {
  fileFormat?: string | null;
}

export interface GetAccountListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  companyId?: string | null;
  accountSubType?: AccountSubType | null;
  isGroup?: boolean | null;
}

export interface GetBankAccountBalanceListDto extends PagedAndSortedResultRequestDto {
  bankAccountId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface GetBankAccountListDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  filter?: string | null;
  isCompanyAccount?: boolean | null;
}

export interface GetBankAccountSubtypeListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  isActive?: boolean | null;
}

export interface GetBankAccountTypeListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  isActive?: boolean | null;
}

export interface GetBankClearanceEntriesInput {
  bankAccountId: string;
  companyId: string;
  fromDate: string;
  toDate: string;
  includeCleared?: boolean;
}

export interface GetBankGuaranteeListInput extends CompanyFilteredPagedRequestDto {
  bgType?: BankGuaranteeType | null;
}

export interface GetBankListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  isActive?: boolean | null;
}

export interface GetBankReconciliationStatementInput {
  bankAccountId: string;
  companyId: string;
  reportDate: string;
  financeBook?: string | null;
}

export interface GetBankTransactionsDto extends PagedAndSortedResultRequestDto {
  bankAccountId: string;
  isReconciled?: boolean | null;
  dateFrom?: string | null;
  dateTo?: string | null;
}

export interface GetChequePrintTemplateListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
}

export interface GetCostCenterListDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  filter?: string | null;
}

export interface GetExchangeRateRevaluationListDto extends PagedResultRequestDto {
  companyId: string;
  status?: ExchangeRateRevaluationStatus | null;
}

export interface GetFilteredAccountsDto {
  companyId?: string;
  accountRows?: AccountFilterRowDto[];
}

export interface GetJournalEntryTemplateListDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
}

export interface GetLedgerHealthMonitorSettingsInput {
  companyId?: string;
}

export interface GetLedgerHealthRecordsInput extends PagedAndSortedResultRequestDto {
  companyId?: string;
}

export interface GetOutstandingForBatchDto {
  companyId?: string;
  partyType?: string;
  partyId?: string;
}

export interface GetUnreconcilePaymentListDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
}

export interface GetUpcomingPaymentsDueInput {
  companyId?: string;
  daysAhead?: number;
  supplierId?: string | null;
}

export interface GlRepostResultDto {
  successCount?: number;
  skippedCount?: number;
  failedCount?: number;
  totalProcessed?: number;
  hasErrors?: boolean;
  errors?: string[];
}

export interface GrossAndNetProfitReportDto {
  companyId?: string;
  currencyCode?: string;
  fromDate?: string;
  toDate?: string;
  periodLabels?: string[];
  nothingIncludedInGross?: boolean;
  grossIncomeTotal?: number;
  grossExpenseTotal?: number;
  grossProfit?: number;
  nonGrossIncomeTotal?: number;
  nonGrossExpenseTotal?: number;
  netProfit?: number;
  rows?: GrossAndNetProfitRowDto[];
}

export interface GrossAndNetProfitRequestDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  periodicity?: string;
  accumulatedValues?: boolean;
  costCenterId?: string | null;
  projectId?: string | null;
}

export interface GrossAndNetProfitRowDto {
  accountId?: string | null;
  accountCode?: string;
  accountName?: string;
  accountType?: string;
  parentAccountId?: string | null;
  isGroup?: boolean;
  includeInGross?: boolean;
  indent?: number;
  rowKind?: string;
  periodAmounts?: number[];
  total?: number;
}

export interface ImportBankTransactionDto {
  companyId: string;
  bankAccountId: string;
  transactionDate: string;
  description: string;
  amount: number;
  referenceNumber?: string | null;
}

export interface ImportCoaDto {
  companyId?: string;
  rows?: ImportCoaRowDto[];
}

export interface ImportCoaRowDto {
  accountCode?: string;
  accountName?: string;
  accountType?: AccountType;
  isGroup?: boolean;
  parentCode?: string | null;
  subType?: AccountSubType | null;
}

export interface InternalTransferResultDto {
  paymentEntryId?: string;
  paymentNumber?: string | null;
  sourceTransactionId?: string;
  mirrorTransactionId?: string | null;
}

export interface InvalidLedgerEntriesReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  rows?: InvalidLedgerEntryRowDto[];
}

export interface InvalidLedgerEntriesRequestDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  accountIds?: string[] | null;
  voucherNo?: string | null;
}

export interface InvalidLedgerEntryRowDto {
  voucherType?: string;
  voucherId?: string;
  voucherNo?: string;
  ledgerSource?: string;
  reason?: string;
}

export interface InvoiceDiscountingDto extends EntityDto<string> {
  companyId?: string;
  postingDate?: string;
  loanStartDate?: string | null;
  loanPeriodDays?: number;
  loanEndDate?: string | null;
  status?: number;
  totalAmount?: number;
  bankCharges?: number;
  shortTermLoanAccountId?: string;
  shortTermLoanAccountName?: string | null;
  bankAccountId?: string;
  bankAccountName?: string | null;
  bankChargesAccountId?: string;
  bankChargesAccountName?: string | null;
  accountsReceivableCreditAccountId?: string;
  accountsReceivableCreditAccountName?: string | null;
  accountsReceivableDiscountedAccountId?: string;
  accountsReceivableDiscountedAccountName?: string | null;
  accountsReceivableUnpaidAccountId?: string;
  accountsReceivableUnpaidAccountName?: string | null;
  sanctionJournalEntryId?: string | null;
  disbursementJournalEntryId?: string | null;
  settlementJournalEntryId?: string | null;
  invoices?: InvoiceDiscountingInvoiceDto[];
}

export interface InvoiceDiscountingInvoiceDto {
  salesInvoiceId?: string;
  invoiceNumber?: string | null;
  customerId?: string;
  customerName?: string | null;
  outstandingAmount?: number;
}

export interface InvoiceForDiscountingDto {
  invoiceId?: string;
  invoiceNumber?: string;
  customerId?: string;
  customerName?: string;
  issueDate?: string;
  outstandingAmount?: number;
}

export interface JournalEntryAccountDetailsDto {
  accountCurrency?: string;
  companyCurrency?: string;
  exchangeRate?: number;
  partyType?: string | null;
}

export interface JournalEntryCreatedResultDto {
  journalEntryId?: string;
  entryNumber?: string;
  amount?: number;
  voucherType?: string;
  bankTransactionId?: string;
  isReconciled?: boolean;
}

export interface JournalEntryDto extends EntityDto<string> {
  companyId?: string;
  fiscalYearId?: string;
  entryNumber?: string | null;
  postingDate?: string;
  voucherType?: JournalEntryVoucherType;
  referenceType?: string | null;
  referenceId?: string | null;
  referenceNumber?: string | null;
  narration?: string | null;
  status?: string;
  totalDebit?: number;
  totalCredit?: number;
  difference?: number;
  isMultiCurrency?: boolean;
  reversalOfId?: string | null;
  reversalOfEntryNumber?: string | null;
  hasActiveReversal?: boolean;
  lines?: JournalEntryLineDto[];
}

export interface JournalEntryLineDto {
  id?: string;
  accountId?: string;
  accountName?: string | null;
  accountCode?: string | null;
  amount?: number;
  isDebit?: boolean;
  description?: string | null;
  partyId?: string | null;
  partyType?: string | null;
  costCenterId?: string | null;
  projectId?: string | null;
  accountCurrency?: string | null;
  amountInAccountCurrency?: number;
  exchangeRate?: number;
}

export interface JournalEntryTemplateDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  templateName?: string;
  voucherType?: JournalEntryVoucherType;
  isActive?: boolean;
  lines?: JournalEntryTemplateLineDto[];
}

export interface JournalEntryTemplateLineDto {
  id?: string;
  accountId?: string;
  accountCode?: string | null;
  accountName?: string | null;
  isDebit?: boolean;
  defaultAmount?: number;
  partyType?: string | null;
  description?: string | null;
}

export interface LedgerHealthCheckRunResultDto {
  isHealthy?: boolean;
  totalChecked?: number;
  issues?: LedgerHealthRecordDto[];
}

export interface LedgerHealthMonitorSettingsDto {
  companyId?: string;
  isEnabled?: boolean;
  lookbackPeriodDays?: number;
}

export interface LedgerHealthRecordDto extends EntityDto<string> {
  checkType?: string;
  severity?: string;
  description?: string;
  voucherType?: string | null;
  voucherId?: string | null;
  difference?: number | null;
  checkedAt?: string;
}

export interface LinkedAllocationDto {
  paymentVoucherType?: string;
  paymentVoucherId?: string;
  paymentVoucherNumber?: string;
  paymentDate?: string;
  invoiceVoucherType?: string;
  invoiceVoucherId?: string;
  invoiceVoucherNumber?: string;
  invoiceDate?: string;
  allocatedAmount?: number;
  accountCurrency?: string;
}

export interface MakePaymentRecordsDto {
  supplierId: string;
  modeOfPayment?: string | null;
}

export interface MatchCandidate {
  voucherType?: string;
  paymentEntryId?: string | null;
  journalEntryId?: string | null;
  paymentNumber?: string | null;
  amount?: number;
  postingDate?: string;
  referenceNumber?: string | null;
  rank?: number;
}

export interface MatchCandidateDto {
  voucherType?: string;
  paymentEntryId?: string | null;
  journalEntryId?: string | null;
  paymentNumber?: string | null;
  amount?: number;
  postingDate?: string;
  referenceNumber?: string | null;
  rank?: number;
}

export interface MergeAccountDto {
  oldAccountId?: string;
  newAccountId?: string;
}

export interface MirrorTransactionDto {
  transactionId?: string;
  bankAccountId?: string;
  referenceNumber?: string | null;
  transactionDate?: string;
  deposit?: number;
  withdrawal?: number;
  currencyCode?: string;
}

export interface ModeOfPaymentDto extends EntityDto<string> {
  name?: string;
  type?: string;
  isActive?: boolean;
  defaultAccountId?: string | null;
  companyId?: string | null;
}

export interface MonthEndCheckDto {
  name?: string;
  passed?: boolean;
  details?: string | null;
}

export interface MonthEndCloseRequestDto {
  companyId?: string;
  periodEndDate?: string;
}

export interface MonthEndCloseStatusDto {
  companyId?: string;
  periodEndDate?: string;
  isTrialBalanceBalanced?: boolean;
  hasPeriodClosingVoucher?: boolean;
  isPeriodClosed?: boolean;
  isFullyClosed?: boolean;
}

export interface MonthEndReadinessDto {
  companyId?: string;
  periodEndDate?: string;
  isReady?: boolean;
  passedCount?: number;
  totalChecks?: number;
  checks?: MonthEndCheckDto[];
}

export interface MonthlyDistributionDto extends EntityDto<string> {
  distributionName?: string;
  fiscalYearId?: string | null;
  percentages?: MonthlyDistributionPercentageDto[];
}

export interface MonthlyDistributionPercentageDto {
  month?: number;
  percentageAllocation?: number;
}

export interface MonthlyProfitLossReportDto {
  year?: number;
  companyId?: string;
  monthLabels?: string[];
  revenueRows?: MonthlyProfitLossRowDto[];
  expenseRows?: MonthlyProfitLossRowDto[];
  monthlyRevenue?: number[];
  monthlyExpense?: number[];
  monthlyNetProfit?: number[];
  annualRevenue?: number;
  annualExpense?: number;
  annualNetProfit?: number;
}

export interface MonthlyProfitLossRequestDto {
  companyId: string;
  year: number;
  startMonth?: number;
}

export interface MonthlyProfitLossRowDto {
  accountId?: string;
  accountCode?: string;
  accountName?: string;
  accountType?: string;
  monthlyAmounts?: number[];
  annualTotal?: number;
}

export interface Mt940ImportInput {
  companyId?: string;
  bankAccountId?: string;
  mt940Content?: string;
  tenantId?: string | null;
  currencyCode?: string | null;
}

export interface OpeningBalanceResultDto {
  journalEntryId?: string;
  entryNumber?: string;
  totalDebit?: number;
  totalCredit?: number;
  temporaryOpeningAmount?: number;
  message?: string;
}

export interface OpeningInvoiceLineDto {
  customerId?: string | null;
  supplierId?: string | null;
  itemId?: string | null;
  outstandingAmount: number;
  dueDate?: string | null;
  supplierInvoiceNumber?: string | null;
}

export interface OpeningInvoiceResultDto {
  created?: number;
  failed?: number;
  errors?: string[];
  message?: string;
}

export interface OpeningJournalLineDto {
  accountId: string;
  debit?: number;
  credit?: number;
  partyType?: string | null;
  partyId?: string | null;
}

export interface OpeningStatusDto {
  companyId?: string;
  temporaryOpeningBalance?: number;
  isBalanced?: boolean;
  openingSalesInvoiceCount?: number;
  openingPurchaseInvoiceCount?: number;
  openingJournalEntryCount?: number;
  message?: string;
}

export interface OutstandingInvoiceDto {
  accountId?: string | null;
  voucherId?: string;
  voucherType?: string;
  outstanding?: number;
}

export interface OutstandingInvoiceForPaymentDto {
  invoiceId?: string;
  invoiceNumber?: string;
  issueDate?: string;
  dueDate?: string | null;
  grandTotal?: number;
  outstanding?: number;
  currencyCode?: string;
  invoiceType?: string;
  daysOverdue?: number;
  isOverdue?: boolean;
}

export interface OutstandingOrderForPaymentDto {
  orderId?: string;
  orderNumber?: string;
  orderDate?: string;
  grandTotal?: number;
  advancePaid?: number;
  pendingAdvance?: number;
  currencyCode?: string;
  orderType?: string;
  partyName?: string | null;
}

export interface PartyDashboardDto {
  ytdBilling?: number;
  totalUnpaid?: number;
  loyaltyPoints?: number;
  companies?: CompanyReferenceDto[];
}

export interface PartyLinkDto extends EntityDto<string> {
  primaryPartyType?: string;
  primaryPartyId?: string;
  secondaryPartyType?: string;
  secondaryPartyId?: string;
}

export interface PartyOutstandingDto {
  invoices?: OutstandingInvoiceForPaymentDto[];
  orders?: OutstandingOrderForPaymentDto[];
  totalInvoiceOutstanding?: number;
  totalOrderPending?: number;
}

export interface PartyStatementSummaryDto {
  partyId?: string;
  partyName?: string;
  partyType?: string;
  openingBalance?: number;
  invoicedAmount?: number;
  paidAmount?: number;
  closingBalance?: number;
  aging?: AgingBucketDto | null;
}

export interface PartyTrialBalanceReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  partyType?: string;
  currency?: string;
  rows?: PartyTrialBalanceRowDto[];
  totalOpeningDebit?: number;
  totalOpeningCredit?: number;
  totalDebit?: number;
  totalCredit?: number;
  totalClosingDebit?: number;
  totalClosingCredit?: number;
}

export interface PartyTrialBalanceRequestDto {
  companyId: string;
  fromDate: string;
  toDate: string;
  partyType?: string;
  partyId?: string | null;
  accountId?: string | null;
  excludeZeroBalanceParties?: boolean;
  showZeroValues?: boolean;
}

export interface PartyTrialBalanceRowDto {
  partyId?: string;
  partyName?: string;
  partyType?: string;
  openingDebit?: number;
  openingCredit?: number;
  debit?: number;
  credit?: number;
  closingDebit?: number;
  closingCredit?: number;
  currency?: string;
}

export interface PayableInvoiceInfoDto {
  invoiceId?: string;
  invoiceNumber?: string;
  supplierId?: string;
  partyAccountId?: string;
  outstanding?: number;
  currencyCode?: string;
}

export interface PayableInvoicePartitionDto {
  payable?: PayableInvoiceInfoDto[];
  excluded?: ExcludedInvoiceDto[];
  totalPayable?: number;
  paymentEntryCount?: number;
}

export interface PaymentEntryDto extends EntityDto<string> {
  companyId?: string;
  paymentNumber?: string | null;
  paymentType?: string;
  postingDate?: string;
  modeOfPayment?: string | null;
  paidAmount?: number;
  receivedAmount?: number;
  exchangeRate?: number;
  sourceExchangeRate?: number;
  targetExchangeRate?: number;
  paidAmountAfterTax?: number;
  receivedAmountAfterTax?: number;
  basePaidAmountAfterTax?: number;
  baseReceivedAmountAfterTax?: number;
  currencyCode?: string;
  status?: string;
  referenceNumber?: string | null;
  referenceDate?: string | null;
  paidFromAccountId?: string;
  paidToAccountId?: string;
  paidFromBankAccountId?: string | null;
  paidFromBankAccountName?: string | null;
  paidToBankAccountId?: string | null;
  paidToBankAccountName?: string | null;
  paidFromAccountCurrency?: string | null;
  paidFromAccountType?: string | null;
  paidToAccountCurrency?: string | null;
  paidToAccountType?: string | null;
  partyType?: string | null;
  partyId?: string | null;
  partyName?: string | null;
  remarks?: string | null;
  taxes?: PaymentEntryTaxDto[];
  references?: PaymentReferenceDto[];
}

export interface PaymentEntryTaxDto {
  id?: string;
  accountId: string;
  accountName?: string | null;
  chargeType: PaymentTaxChargeType;
  rate?: number;
  taxAmount?: number;
  baseTaxAmount?: number;
  includedInPaidAmount?: boolean;
  addDeductTax?: TaxAddDeduct;
  description?: string | null;
  costCenterId?: string | null;
  dunningId?: string | null;
}

export interface PaymentLedgerRepostResultDto {
  totalVouchers?: number;
  successCount?: number;
  failedCount?: number;
  hasErrors?: boolean;
  errors?: string[];
}

export interface PaymentOrderDto extends AuditedEntityDto<string> {
  companyId?: string;
  orderNumber?: string | null;
  paymentOrderType?: PaymentOrderType;
  postingDate?: string;
  partyId?: string | null;
  companyBankAccountId?: string;
  status?: number;
  fulfillmentStatus?: string;
  amendedFromId?: string | null;
  references?: PaymentOrderReferenceDto[];
}

export interface PaymentOrderReferenceDto {
  id?: string;
  referenceType?: string;
  referenceId?: string;
  amount?: number;
  supplierId?: string | null;
  modeOfPayment?: string | null;
  bankAccountId?: string;
  paymentReference?: string | null;
}

export interface PaymentOrderSummaryDto {
  paymentOrderId?: string;
  orderNumber?: string | null;
  status?: number;
  fulfillmentStatus?: string;
  totalReferences?: number;
  totalAmount?: number;
  distinctSuppliersCount?: number;
  amountByModeOfPayment?: Record<string, number>;
}

export interface PaymentPeriodBasedOnInvoiceDateReportDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  paymentType?: string;
  currencyCode?: string;
  rows?: PaymentPeriodBasedOnInvoiceDateRowDto[];
  totalAmount?: number;
  totalRange0To30?: number;
  totalRange31To60?: number;
  totalRange61To90?: number;
  totalRange90Above?: number;
}

export interface PaymentPeriodBasedOnInvoiceDateRequestDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  paymentType?: string;
  partyType?: string | null;
  partyId?: string | null;
}

export interface PaymentPeriodBasedOnInvoiceDateRowDto {
  paymentDocumentType?: string;
  paymentDocumentId?: string;
  paymentDocumentNo?: string;
  partyType?: string;
  partyId?: string;
  partyName?: string;
  postingDate?: string;
  invoiceType?: string | null;
  invoiceId?: string | null;
  invoiceNo?: string | null;
  invoicePostingDate?: string | null;
  dueDate?: string | null;
  amount?: number;
  remarks?: string | null;
  age?: number;
  range0To30?: number;
  range31To60?: number;
  range61To90?: number;
  range90Above?: number;
  delayInPaymentDays?: number;
}

export interface PaymentReferenceDto {
  id?: string;
  referenceType: string;
  referenceId: string;
  referenceNumber?: string | null;
  totalAmount?: number;
  outstandingAmount?: number;
  allocatedAmount: number;
  exchangeRate?: number;
  paymentTermId?: string | null;
  paymentRequestId?: string | null;
  advanceVoucherType?: string | null;
  advanceVoucherId?: string | null;
}

export interface PaymentRequestDto extends EntityDto<string> {
  companyId?: string;
  paymentRequestType?: string;
  referenceDoctype?: string;
  referenceId?: string;
  referenceNumber?: string | null;
  partyId?: string;
  partyType?: string;
  partyName?: string | null;
  emailTo?: string | null;
  subject?: string | null;
  message?: string | null;
  grandTotal?: number;
  outstandingAmount?: number;
  currency?: string;
  bankAccountId?: string | null;
  paymentGateway?: string | null;
  paymentUrl?: string | null;
  status?: number;
  isASubscription?: boolean;
  subscriptionId?: string | null;
  paymentEntryId?: string | null;
  muteEmail?: boolean;
  lastEmailSentAt?: string | null;
  creationTime?: string;
  emailWarning?: string | null;
}

export interface PaymentRequestPaymentDto extends EntityDto<string> {
  paymentEntryId?: string;
  paymentNumber?: string | null;
  postingDate?: string;
  amount?: number;
  isReversed?: boolean;
}

export interface PaymentRequestReferenceDefaultsDto {
  companyId?: string;
  paymentRequestType?: string;
  referenceDoctype?: string;
  referenceId?: string;
  referenceNumber?: string | null;
  partyType?: string;
  partyId?: string;
  partyName?: string | null;
  emailTo?: string | null;
  currency?: string;
  referenceGrandTotal?: number;
  existingRequestedAmount?: number;
  remainingRequestableAmount?: number;
  defaultBankAccountId?: string | null;
  isASubscription?: boolean;
  subscriptionId?: string | null;
  suggestedSubject?: string | null;
  suggestedMessage?: string | null;
}

export interface PaymentRequestSubscriptionPlanDto {
  planId?: string;
  itemId?: string;
  itemName?: string | null;
  qty?: number;
  rate?: number;
  amount?: number;
}

export interface PaymentRequestSummaryDto {
  id?: string;
  paymentRequestType?: string;
  referenceDoctype?: string;
  referenceId?: string;
  partyType?: string;
  partyId?: string;
  partyName?: string | null;
  grandTotal?: number;
  outstandingAmount?: number;
  currency?: string;
  status?: number;
  statusName?: string;
  paymentUrl?: string | null;
  paymentGateway?: string | null;
  paymentEntryId?: string | null;
  canEdit?: boolean;
  canDelete?: boolean;
  canSubmit?: boolean;
  canPay?: boolean;
  canResendEmail?: boolean;
  canMarkFailed?: boolean;
  canRetry?: boolean;
  canCancel?: boolean;
}

export interface PaymentTermDto {
  id?: string;
  invoicePortion?: number;
  creditDays?: number;
  description?: string | null;
  modeOfPaymentId?: string | null;
}

export interface PaymentTermsTemplateDto extends EntityDto<string> {
  name?: string;
  isActive?: boolean;
  terms?: PaymentTermDto[];
}

export interface PcvGlEntryDto {
  accountId?: string;
  accountName?: string | null;
  debit?: number;
  credit?: number;
  costCenterId?: string | null;
  postingDate?: string;
}

export interface PeriodClosingStockDifferenceDto {
  accountBalance?: number;
  stockValue?: number;
  difference?: number;
  tolerance?: number;
  withinTolerance?: boolean;
  hasStockTransactions?: boolean;
}

export interface PeriodClosingVoucherDto extends EntityDto<string> {
  companyId?: string;
  fiscalYearId?: string;
  voucherNumber?: string | null;
  postingDate?: string;
  transactionDate?: string;
  closingAccountId?: string;
  closingAccountName?: string | null;
  totalClosingAmount?: number;
  stockValueDifference?: number | null;
  status?: number;
  remarks?: string | null;
  entryCount?: number;
}

export interface PreviewDeferredAccountingInput {
  companyId: string;
  type: DeferredAccountingType;
  accountId?: string | null;
  startDate: string;
  endDate: string;
}

export interface ProcessDeferredAccountingDto extends FullAuditedEntityDto<string> {
  processNumber?: string;
  companyId?: string;
  companyName?: string | null;
  type?: DeferredAccountingType;
  accountId?: string | null;
  accountName?: string | null;
  postingDate?: string;
  startDate?: string;
  endDate?: string;
  isSubmitted?: boolean;
  isCancelled?: boolean;
  entriesProcessed?: number;
}

export interface ProcessDeferredAccountingGetListInput extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  companyId?: string | null;
  type?: DeferredAccountingType | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface ProcessDeferredAccountingSummaryDto {
  id?: string;
  processNumber?: string;
  isSubmitted?: boolean;
  isCancelled?: boolean;
  entriesProcessed?: number;
}

export interface ProcessPaymentReconciliationDto extends EntityDto<string> {
  companyId?: string;
  partyType?: string;
  partyId?: string;
  receivablePayableAccountId?: string;
  defaultAdvanceAccountId?: string | null;
  status?: number;
  statusName?: string;
  reconciledCount?: number;
  errorLog?: string | null;
  creationTime?: string;
}

export interface ProcessPaymentReconciliationProgressDto {
  id?: string;
  status?: number;
  statusName?: string;
  reconciledCount?: number;
  canPause?: boolean;
  canResume?: boolean;
  canCancel?: boolean;
  errorLog?: string | null;
}

export interface ProfitLossByCostCenterDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  totalRevenue?: number;
  totalExpense?: number;
  netProfit?: number;
  overallMargin?: number;
  costCenters?: CostCenterPLRowDto[];
}

export interface ProfitLossReportDto {
  fromDate?: string;
  toDate?: string;
  companyId?: string;
  revenueRows?: ProfitLossRowDto[];
  expenseRows?: ProfitLossRowDto[];
  totalRevenue?: number;
  totalExpense?: number;
  netProfitOrLoss?: number;
  netProfitMarginPercentage?: number | null;
  totalExpenseMarginPercentage?: number | null;
  previousTotalRevenue?: number | null;
  previousTotalExpense?: number | null;
  previousNetProfitOrLoss?: number | null;
  previousFromDate?: string | null;
  previousToDate?: string | null;
}

export interface ProfitLossRequestDto {
  companyId: string;
  fromDate: string;
  toDate: string;
  includeComparison?: boolean;
  financeBook?: string | null;
  includeDefaultBookEntries?: boolean;
}

export interface ProfitLossRowDto {
  accountId?: string;
  accountCode?: string;
  accountName?: string;
  accountType?: string;
  amount?: number;
  previousPeriodAmount?: number | null;
  growthPercentage?: number | null;
  marginPercentage?: number | null;
  level?: number;
  isGroup?: boolean;
}

export interface ProfitabilityAnalysisReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  basedOn?: string;
  financeBook?: string | null;
  includeDefaultBookEntries?: boolean;
  rows?: ProfitabilityAnalysisRowDto[];
  totalIncome?: number;
  totalExpense?: number;
  totalGrossProfitOrLoss?: number;
}

export interface ProfitabilityAnalysisRequestDto {
  companyId: string;
  fromDate: string;
  toDate: string;
  basedOn?: string;
  financeBook?: string | null;
  includeDefaultBookEntries?: boolean;
  showZeroValues?: boolean;
}

export interface ProfitabilityAnalysisRowDto {
  dimensionId?: string;
  dimensionName?: string;
  dimensionCode?: string | null;
  parentDimensionId?: string | null;
  isGroup?: boolean;
  level?: number;
  income?: number;
  expense?: number;
  grossProfitOrLoss?: number;
}

export interface RebuildClosingBalanceDto {
  companyId?: string;
  closingDate?: string;
  period?: string;
}

export interface ReconcileAllocationDto {
  paymentVoucherId: string;
  paymentVoucherType: string;
  invoiceVoucherId: string;
  invoiceVoucherType: string;
  allocatedAmount: number;
}

export interface ReconcileBankTransactionDto {
  transactionId: string;
  paymentEntryId?: string | null;
  journalEntryId?: string | null;
  matchedDocumentRef?: string | null;
}

export interface ReconcilePaymentDto {
  partyType: string;
  partyId: string;
  companyId?: string;
  accountId?: string | null;
  allocations: ReconcileAllocationDto[];
}

export interface RepostAccountingLedgerDto extends EntityDto<string> {
  companyId?: string;
  status?: number;
  statusName?: string;
  errorLog?: string | null;
  creationTime?: string;
  vouchers?: RepostAccountingLedgerVoucherDto[];
}

export interface RepostAccountingLedgerVoucherDto extends EntityDto<string> {
  voucherType?: string;
  voucherId?: string;
  voucherNumber?: string;
  status?: number;
  statusName?: string;
  errorMessage?: string | null;
}

export interface RepostAccountingLedgerVoucherInputDto {
  voucherType?: string;
  voucherId?: string;
}

export interface RepostBatchGlDto {
  companyId?: string;
  vouchers?: RepostVoucherRefDto[];
}

export interface RepostGlDto {
  companyId?: string;
  voucherType?: string;
  voucherId?: string;
}

export interface RepostPaymentLedgerDto {
  companyId?: string;
  voucherType?: string;
  voucherId?: string;
}

export interface RepostPaymentLedgerForCompanyDto {
  companyId?: string;
  fromDate?: string;
}

export interface RepostVoucherRefDto {
  voucherType?: string;
  voucherId?: string;
}

export interface RepostableVoucherDto {
  voucherType?: string;
  voucherId?: string;
  voucherNumber?: string;
  postingDate?: string;
}

export interface ResendPaymentEmailResultDto {
  success?: boolean;
  message?: string;
  sentTo?: string | null;
}

export interface RevaluationAccountDto {
  accountId?: string;
  accountName?: string | null;
  accountCurrency?: string;
  partyType?: string | null;
  partyId?: string | null;
  partyName?: string | null;
  balanceInAccountCurrency?: number;
  balanceInCompanyCurrency?: number;
  currentExchangeRate?: number;
  newExchangeRate?: number;
  newBalanceInAccountCurrency?: number;
  newBalanceInCompanyCurrency?: number;
  zeroBalance?: boolean;
  gainLoss?: number;
}

export interface RevaluationJournalDto {
  id?: string;
  entryNumber?: string | null;
  postingDate?: string;
  status?: DocumentStatus;
  voucherType?: JournalEntryVoucherType;
  totalDebit?: number;
  isReversal?: boolean;
}

export interface RevaluationRateDto {
  accountId?: string;
  partyId?: string | null;
  newExchangeRate?: number;
}

export interface RunLedgerHealthCheckDto {
  companyId?: string;
}

export interface SalesPartnersCommissionReportDto {
  companyId?: string;
  currencyCode?: string;
  fromDate?: string | null;
  toDate?: string | null;
  totalInvoicedAmount?: number;
  totalEligibleAmount?: number;
  totalCommission?: number;
  rows?: SalesPartnersCommissionRowDto[];
}

export interface SalesPartnersCommissionRequestDto {
  companyId: string;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface SalesPartnersCommissionRowDto {
  salesPartnerId?: string;
  salesPartnerName?: string;
  currencyCode?: string;
  invoiceCount?: number;
  invoicedAmount?: number;
  amountEligibleForCommission?: number;
  totalCommission?: number;
  averageCommissionRate?: number | null;
}

export interface SendPaymentReminderInput {
  partyId?: string;
  partyName?: string;
  partyType?: string;
  overdueAmount?: number;
  invoiceCount?: number;
}

export interface SetClearanceDateDto {
  entries: BankClearanceDocRefDto[];
  clearanceDate?: string | null;
}

export interface ShareBalanceEntryDto {
  shareTypeId?: string;
  fromNo?: number;
  toNo?: number;
  noOfShares?: number;
  rate?: number;
  amount?: number;
  isCompany?: boolean;
  currentState?: string | null;
}

export interface ShareBalanceReportDto {
  date?: string;
  shareholderId?: string | null;
  shareholderTitle?: string;
  companyId?: string | null;
  rows?: ShareBalanceRowDto[];
  totalNoOfShares?: number;
  totalAmount?: number;
}

export interface ShareBalanceRequestDto {
  date?: string;
  shareholderId?: string | null;
  companyId?: string | null;
}

export interface ShareBalanceRowDto {
  shareholderId?: string;
  shareholderTitle?: string;
  shareTypeId?: string;
  shareTypeTitle?: string;
  noOfShares?: number;
  averageRate?: number;
  amount?: number;
}

export interface ShareLedgerReportDto {
  date?: string;
  shareholderId?: string | null;
  shareholderTitle?: string;
  companyId?: string | null;
  rows?: ShareLedgerRowDto[];
  totalNoOfShares?: number;
  totalAmount?: number;
}

export interface ShareLedgerRequestDto {
  date?: string;
  shareholderId?: string | null;
  companyId?: string | null;
}

export interface ShareLedgerRowDto {
  shareholderId?: string;
  shareholderTitle?: string;
  date?: string;
  transferType?: string;
  rawTransferType?: ShareTransferType;
  shareTypeId?: string;
  shareTypeTitle?: string;
  fromNo?: number;
  toNo?: number;
  noOfShares?: number;
  rate?: number;
  amount?: number;
  companyId?: string;
  companyName?: string;
  shareTransferId?: string;
}

export interface ShareTransferDto extends EntityDto<string> {
  companyId?: string;
  transferType?: number;
  date?: string;
  fromShareholderId?: string | null;
  fromFolioNo?: string | null;
  toShareholderId?: string | null;
  toFolioNo?: string | null;
  shareTypeId?: string;
  fromNo?: number;
  toNo?: number;
  noOfShares?: number;
  rate?: number;
  amount?: number;
  equityOrLiabilityAccountId?: string;
  assetAccountId?: string | null;
  remarks?: string | null;
  status?: number;
}

export interface ShareTypeDto extends EntityDto<string> {
  title?: string;
  description?: string | null;
}

export interface ShareholderDto extends EntityDto<string> {
  companyId?: string;
  title?: string;
  folioNo?: string | null;
  isCompany?: boolean;
  shareBalances?: ShareBalanceEntryDto[];
}

export interface StatementEntryDto {
  date?: string;
  documentType?: string;
  documentNumber?: string;
  documentId?: string;
  debitAmount?: number;
  creditAmount?: number;
  runningBalance?: number;
}

export interface StatementOfAccountsDto {
  customerId?: string;
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  openingBalance?: number;
  closingBalance?: number;
  totalDebit?: number;
  totalCredit?: number;
  entries?: StatementEntryDto[];
}

export interface SubmitInvoiceDiscountingDto {
  loanStartDate?: string;
  loanPeriodDays?: number;
}

export interface SubmitPeriodClosingVoucherDto {
  stockValueDifference?: number | null;
}

export interface SubscriptionSettingsDto extends FullAuditedEntityDto<string> {
  gracePeriod?: number;
  cancelAfterGrace?: boolean;
  prorate?: boolean;
}

export interface SupplierStatementDto {
  supplierId?: string;
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  openingBalance?: number;
  closingBalance?: number;
  totalInvoiced?: number;
  totalPaid?: number;
  totalDebit?: number;
  totalCredit?: number;
  entries?: StatementEntryDto[];
}

export interface TestCurrencyExchangeApiRequestDto {
  fromCurrency?: string | null;
  toCurrency?: string | null;
  transactionDate?: string | null;
}

export interface TestCurrencyExchangeApiResponseDto {
  success?: boolean;
  exchangeRate?: number;
  resolvedUrl?: string | null;
  rawResponse?: string | null;
  errorMessage?: string | null;
}

export interface TrialBalanceReportDto {
  asOfDate?: string;
  companyId?: string;
  currencyCode?: string | null;
  isConsolidated?: boolean;
  consolidatedCompanyCount?: number;
  rows?: TrialBalanceRowDto[];
  totalDebit?: number;
  totalCredit?: number;
}

export interface TrialBalanceRequestDto {
  companyId: string;
  asOfDate: string;
  fiscalYearId?: string | null;
  includeSubsidiaries?: boolean;
  financeBook?: string | null;
}

export interface TrialBalanceRowDto {
  accountId?: string;
  accountCode?: string;
  accountName?: string;
  accountType?: string;
  isGroup?: boolean;
  level?: number;
  openingDebit?: number;
  openingCredit?: number;
  debit?: number;
  credit?: number;
  closingDebit?: number;
  closingCredit?: number;
}

export interface UnreconcileDto {
  paymentVoucherType: string;
  paymentVoucherId: string;
  invoiceVoucherType: string;
  invoiceVoucherId: string;
}

export interface UnreconcilePaymentAllocationDto {
  id?: string;
  paymentLedgerEntryId?: string;
  againstVoucherType?: string;
  againstVoucherId?: string;
  amount?: number;
  unlinked?: boolean;
}

export interface UnreconcilePaymentDto extends AuditedEntityDto<string> {
  companyId?: string;
  voucherType?: UnreconcileVoucherType;
  voucherId?: string;
  status?: number;
  allocations?: UnreconcilePaymentAllocationDto[];
}

export interface UnreconciledPaymentDto {
  voucherId?: string;
  voucherType?: string;
  documentNumber?: string | null;
  postingDate?: string;
  totalAmount?: number;
  unallocatedAmount?: number;
  currencyCode?: string;
  exchangeRate?: number;
}

export interface UpcomingPaymentDueDto {
  invoiceId?: string;
  invoiceNumber?: string;
  supplierId?: string;
  supplierName?: string;
  dueDate?: string;
  outstandingAmount?: number;
  grandTotal?: number;
  currencyCode?: string | null;
  daysUntilDue?: number;
  weekLabel?: string;
  isOverdue?: boolean;
}

export interface UpcomingPaymentsDueReportDto {
  totalDueThisWeek?: number;
  totalDueNextWeek?: number;
  totalDueNext30Days?: number;
  totalOverdue?: number;
  invoiceCount?: number;
  supplierCount?: number;
  invoices?: UpcomingPaymentDueDto[];
}

export interface UpdateAccountingDimensionDto {
  label: string;
  isMandatory?: boolean;
  hideDisabledValues?: boolean;
  companyId?: string | null;
}

export interface UpdateAccountsSettingsDto {
  unlinkPaymentOnCancellationOfInvoice?: boolean;
  unlinkAdvancePaymentOnCancellationOfOrder?: boolean;
  deleteLinkedLedgerEntries?: boolean;
  enableImmutableLedger?: boolean;
  checkSupplierInvoiceUniqueness?: boolean;
  automaticallyFetchPaymentTerms?: boolean;
  enableSubscription?: boolean;
  enableCommonPartyAccounting?: boolean;
  allowMultiCurrencyInvoicesAgainstSinglePartyAccount?: boolean;
  confirmBeforeResettingPostingDate?: boolean;
  bookStockExpenseGlEntries?: boolean;
  enableDiscountsAndMargin?: boolean;
  enableAccountingDimensions?: boolean;
  maintainSameInternalTransactionRate?: boolean;
  maintainSameRateAction?: string;
  roleToOverrideStopAction?: string | null;
  mergeSimilarAccountHeads?: boolean;
  bookDeferredEntriesBasedOn?: string;
  automaticallyProcessDeferredAccountingEntry?: boolean;
  bookDeferredEntriesViaJournalEntry?: boolean;
  submitJournalEntries?: boolean;
  determineAddressTaxCategoryFrom?: string;
  addTaxesFromItemTaxTemplate?: boolean;
  addTaxesFromTaxesAndChargesTemplate?: boolean;
  bookTaxDiscountLoss?: boolean;
  roundRowWiseTax?: boolean;
  allowStaleExchangeRates?: boolean;
  staleDays?: number;
  autoReconcilePayments?: boolean;
  autoReconciliationJobTrigger?: number;
  reconciliationQueueSize?: number;
  overBillingAllowance?: number;
  creditControllerRole?: string | null;
  enableOverdueBillingThreshold?: boolean;
  roleAllowedToBypassOverdueBilling?: string | null;
  bookAssetDepreciationEntryAutomatically?: boolean;
  calculateDeprUsingTotalDays?: boolean;
  defaultAgeingRange?: string;
  showBalanceInCoa?: boolean;
  enablePartyMatching?: boolean;
  enableFuzzyMatching?: boolean;
  transferMatchDays?: number;
  createPrInDraftStatus?: boolean;
}

export interface UpdateCashierClosingDto {
  date: string;
  fromTime: string;
  toTime: string;
  expense?: number;
  custody?: number;
  returns?: number;
  payments?: CreateUpdateCashierClosingPaymentDto[];
}

export interface UpdateCurrencyExchangeSettingsDto {
  serviceProvider: string;
  apiEndpoint: string;
  accessKey?: string | null;
  url?: string | null;
  useHttp?: boolean;
  disabled?: boolean;
  reqParams?: CreateUpdateCurrencyExchangeSettingsDetailDto[];
  resultKeys?: CreateUpdateCurrencyExchangeSettingsResultDto[];
}

export interface UpdateLedgerHealthMonitorSettingsDto {
  companyId?: string;
  isEnabled?: boolean;
  lookbackPeriodDays?: number;
}

export interface UpdatePaymentRequestDto {
  muteEmail?: boolean;
  grandTotal?: number;
  currency?: string;
  bankAccountId?: string | null;
  paymentGateway?: string | null;
  paymentUrl?: string | null;
  emailTo?: string | null;
  subject?: string | null;
  message?: string | null;
}

export interface UpdateProcessDeferredAccountingDto {
  companyId: string;
  type: DeferredAccountingType;
  accountId?: string | null;
  postingDate: string;
  startDate: string;
  endDate: string;
}

export interface UpdateSubscriptionSettingsDto {
  gracePeriod?: number;
  cancelAfterGrace?: boolean;
  prorate?: boolean;
}

export interface ValidatePayableInvoicesDto {
  invoiceIds: string[];
}

export interface VoucherCreatedResultDto {
  paymentEntryId?: string;
  paymentNumber?: string;
  amount?: number;
  bankCurrencyCode?: string | null;
  paidAmount?: number;
  paidCurrencyCode?: string;
  receivedAmount?: number;
  receivedCurrencyCode?: string;
  paymentType?: string;
  bankTransactionId?: string;
  isReconciled?: boolean;
}

export interface VoucherLedgerDto {
  voucherType?: string;
  voucherId?: string;
  voucherNumber?: string | null;
  entries?: VoucherLedgerEntryDto[];
  totalDebit?: number;
  totalCredit?: number;
  isBalanced?: boolean;
}

export interface VoucherLedgerEntryDto {
  postingDate?: string;
  accountCode?: string | null;
  accountName?: string | null;
  debitAmount?: number;
  creditAmount?: number;
  costCenterName?: string | null;
  description?: string | null;
  financeBook?: string | null;
}

export interface VoucherWiseBalanceReportDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  currencyCode?: string;
  rows?: VoucherWiseBalanceRowDto[];
  unbalancedCount?: number;
  totalDebit?: number;
  totalCredit?: number;
}

export interface VoucherWiseBalanceRequestDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  voucherType?: string | null;
}

export interface VoucherWiseBalanceRowDto {
  voucherType?: string;
  voucherId?: string;
  voucherNo?: string;
  postingDate?: string;
  debit?: number;
  credit?: number;
  difference?: number;
}
