import type { WarehouseType } from './warehouse-type.enum';
import type { AuditedEntityDto, EntityDto, FullAuditedEntityDto, PagedAndSortedResultRequestDto } from '@abp/ng.core';
import type { BarcodeType } from './barcode-type.enum';
import type { MaterialRequestType } from '../purchasing/material-request-type.enum';
import type { QualityActionStatus } from './quality-action-status.enum';
import type { QualityFeedbackDocumentType } from './quality-feedback-document-type.enum';
import type { QualityReviewStatus } from './quality-review-status.enum';
import type { StockEntryType } from './stock-entry-type.enum';
import type { SecondaryItemValuationType } from '../manufacturing/secondary-item-valuation-type.enum';
import type { ItemType } from './item-type.enum';
import type { ValuationMethod } from './valuation-method.enum';
import type { QualityActionType } from './quality-action-type.enum';
import type { DeliveryTripStatus } from './delivery-trip-status.enum';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';
import type { SerialNoStatus } from './serial-no-status.enum';
import type { DocumentStatus } from '../core/document-status.enum';
import type { LandedCostDistributionMethod } from './landed-cost-distribution-method.enum';
import type { NonConformanceStatus } from './non-conformance-status.enum';
import type { InspectionStatus } from './inspection-status.enum';
import type { InspectionType } from './inspection-type.enum';
import type { QualityMeetingStatus } from './quality-meeting-status.enum';

export interface AutoPickBatchDto {
  companyId?: string | null;
  itemId?: string;
  warehouseId?: string;
  requiredStockQty?: number;
  sameDocumentBatchQuantities?: ExcludedBatchQtyDto[] | null;
}

export interface AutoPickBatchesForDocumentDto {
  companyId?: string | null;
  rows?: AutoPickDocumentRowDto[];
}

export interface AutoPickDocumentRowDto {
  rowId?: string;
  itemId?: string;
  warehouseId?: string;
  requiredStockQty?: number;
  preselectedBatchId?: string | null;
  serialAndBatchBundleId?: string | null;
}

export interface AutoPickedBatchAllocationDto {
  rowId?: string;
  itemId?: string;
  warehouseId?: string;
  batchId?: string | null;
  batchNo?: string | null;
  allocatedQty?: number;
  isAllocated?: boolean;
}

export interface AvailableBatchFilterDto {
  companyId?: string | null;
  toDate?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  warehouseType?: WarehouseType | null;
  batchId?: string | null;
  includeExpiredBatches?: boolean;
  searchTerm?: string | null;
}

export interface AvailableBatchItemDto {
  batchId?: string;
  batchNo?: string;
  itemId?: string;
  itemName?: string | null;
  warehouseId?: string;
  warehouseName?: string;
  balanceQuantity?: number;
  reservedQuantity?: number;
  availableQuantity?: number;
  expiryDate?: string | null;
  isExpired?: boolean;
}

export interface AvailableBatchReportDto {
  toDate?: string;
  rows?: AvailableBatchRowDto[];
  totalBatches?: number;
  totalBalanceQty?: number;
  expiredBatchesCount?: number;
}

export interface AvailableBatchRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  stockUom?: string | null;
  warehouseId?: string;
  warehouseName?: string;
  batchId?: string;
  batchNo?: string;
  expiryDate?: string | null;
  balanceQty?: number;
  isExpired?: boolean;
  daysToExpiry?: number | null;
}

export interface AvailableSerialNoFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  searchTerm?: string | null;
}

export interface AvailableSerialNoReportDto {
  fromDate?: string | null;
  toDate?: string | null;
  totalTransactions?: number;
  totalInQty?: number;
  totalOutQty?: number;
  finalBalanceQty?: number;
  finalAvailableSerialCount?: number;
  discrepancyCount?: number;
  rows?: AvailableSerialNoRowDto[];
}

export interface AvailableSerialNoRowDto {
  sleId?: string;
  postingDateTime?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  stockUom?: string | null;
  warehouseId?: string;
  warehouseName?: string;
  inQty?: number;
  outQty?: number;
  balanceQty?: number;
  serialNosMoved?: string[];
  balanceSerialNos?: string[];
  balanceSerialCount?: number;
  incomingRate?: number;
  valuationRate?: number;
  stockValue?: number;
  stockValueDifference?: number;
  voucherType?: string | null;
  voucherId?: string | null;
  voucherNo?: string | null;
  hasDiscrepancy?: boolean;
}

export interface BarcodeScanResultDto {
  success?: boolean;
  scanType?: number;
  scanTypeName?: string;
  barcode?: string;
  message?: string | null;
  itemId?: string | null;
  itemCode?: string | null;
  itemName?: string | null;
  hasSerialNo?: boolean;
  hasBatchNo?: boolean;
  uom?: string | null;
  maintainStock?: boolean;
  serialNoId?: string | null;
  serialNumber?: string | null;
  batchId?: string | null;
  batchNo?: string | null;
  warehouseId?: string | null;
  warehouseName?: string | null;
  action?: number;
  actionName?: string;
}

export interface BatchCustomerSummaryDto {
  customerId?: string;
  customerName?: string;
  totalQuantity?: number;
  deliveryCount?: number;
  firstDeliveryDate?: string;
  lastDeliveryDate?: string;
}

export interface BatchDeliveryTraceDto {
  deliveryNoteId?: string;
  deliveryNumber?: string | null;
  deliveryDate?: string;
  customerId?: string;
  customerName?: string;
  quantityDelivered?: number;
  warehouseId?: string;
}

export interface BatchDto extends AuditedEntityDto<string> {
  batchNo?: string;
  itemId?: string;
  parentBatchId?: string | null;
  referenceDocType?: string | null;
  referenceDocId?: string | null;
  manufacturingDate?: string | null;
  expiryDate?: string | null;
  shelfLifeInDays?: number | null;
  supplierBatchNo?: string | null;
  isDisabled?: boolean;
  isExpired?: boolean;
  allowNegativeStock?: boolean;
  description?: string | null;
}

export interface BatchItemExpiryStatusReportDto {
  fromDate?: string;
  toDate?: string;
  rows?: BatchItemExpiryStatusRowDto[];
  totalBatches?: number;
  expiredCount?: number;
  expiringSoonCount?: number;
  totalQuantity?: number;
}

export interface BatchItemExpiryStatusRequestDto {
  fromDate?: string;
  toDate?: string;
  companyId?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  searchText?: string | null;
}

export interface BatchItemExpiryStatusRowDto {
  batchId?: string;
  batchNo?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  stockUom?: string;
  quantity?: number;
  manufacturingDate?: string | null;
  expiryDate?: string | null;
  expiryInDays?: number | null;
  isExpired?: boolean;
  isExpiringSoon?: boolean;
  warehouseId?: string | null;
  warehouseName?: string | null;
}

export interface BatchMovementEntryDto {
  id?: string;
  postingDate?: string;
  warehouseId?: string;
  warehouseName?: string;
  quantityChange?: number;
  valuationRate?: number;
  voucherType?: string | null;
  voucherId?: string | null;
  isInward?: boolean;
}

export interface BatchMovementHistoryDto {
  batchId?: string;
  batchNo?: string;
  entries?: BatchMovementEntryDto[];
}

export interface BatchSplitTreeNodeDto {
  batchId?: string;
  batchNo?: string;
  parentBatchId?: string | null;
  itemId?: string;
  itemCode?: string;
  itemName?: string | null;
  batchQty?: number;
  stockUom?: string | null;
  referenceDocType?: string | null;
  referenceDocId?: string | null;
  referenceName?: string | null;
  manufacturingDate?: string | null;
  indent?: number;
  children?: BatchSplitTreeNodeDto[];
}

export interface BatchStockBalanceDto {
  batchId?: string;
  batchNo?: string;
  itemId?: string;
  totalQuantity?: number;
  totalValue?: number;
  totalReservedQuantity?: number;
  totalAvailableQuantity?: number;
  warehouseBalances?: BatchWarehouseBalanceDto[];
}

export interface BatchTraceabilityDto {
  batchId?: string;
  batchNo?: string;
  itemId?: string;
  manufacturingDate?: string | null;
  expiryDate?: string | null;
  totalProduced?: number;
  totalDelivered?: number;
  customerCount?: number;
  deliveries?: BatchDeliveryTraceDto[];
  customerSummary?: BatchCustomerSummaryDto[];
}

export interface BatchWarehouseBalanceDto {
  warehouseId?: string;
  warehouseName?: string;
  quantity?: number;
  stockValue?: number;
  valuationRate?: number;
  reservedQuantity?: number;
  availableQuantity?: number;
}

export interface BatchWiseBalanceHistoryFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  warehouseType?: WarehouseType | null;
  itemId?: string | null;
  batchId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  includeZeroStockBatches?: boolean;
  searchTerm?: string | null;
}

export interface BatchWiseBalanceHistoryReportDto {
  totalItemsCount?: number;
  totalBatchesCount?: number;
  totalBalanceQty?: number;
  totalBalanceValue?: number;
  totalReservedQty?: number;
  rows?: BatchWiseBalanceHistoryRowDto[];
}

export interface BatchWiseBalanceHistoryRowDto {
  rowId?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  warehouseId?: string;
  warehouseName?: string;
  batchId?: string;
  batchNo?: string;
  stockUom?: string;
  openingQty?: number;
  inQty?: number;
  outQty?: number;
  balanceQty?: number;
  valuationRate?: number;
  balanceValue?: number;
  reservedQty?: number;
  availableQty?: number;
}

export interface BatchWiseBalanceReportDto {
  rows?: BatchWiseBalanceRowDto[];
  totalBatches?: number;
  totalQuantity?: number;
  totalStockValue?: number;
  totalReservedStock?: number;
  expiredBatchCount?: number;
}

export interface BatchWiseBalanceRowDto {
  itemId?: string;
  itemName?: string;
  batchId?: string;
  batchNo?: string;
  warehouseId?: string;
  warehouseName?: string;
  balance?: number;
  stockValue?: number;
  valuationRate?: number;
  serialNos?: string | null;
  reservedStockQty?: number;
  expiryDate?: string | null;
  expiresInDays?: number | null;
  isExpired?: boolean;
  isDisabled?: boolean;
}

export interface BrandDto extends EntityDto<string> {
  name?: string;
  description?: string | null;
  defaultWarehouseId?: string | null;
  defaultIncomeAccountId?: string | null;
  defaultExpenseAccountId?: string | null;
  isActive?: boolean;
}

export interface BulkPriceUpdateDto {
  priceListId?: string;
  percentageChange?: number;
  itemGroupId?: string | null;
}

export interface BulkPriceUpdateResultDto {
  updatedCount?: number;
  percentageApplied?: number;
}

export interface BundleEntryDto {
  serialNo?: string | null;
  batchNo?: string | null;
  qty?: number;
  rate?: number;
  fgSerialNo?: string | null;
  fgBatchNo?: string | null;
}

export interface CalculateArrivalTimesInput {
  optimizeRoute?: boolean;
  averageSpeedKmH?: number;
}

export interface CancelledVoucherKeyDto {
  voucherType?: string;
  voucherId?: string;
}

export interface CogsByItemGroupFilterDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  warehouseId?: string | null;
}

export interface CogsByItemGroupReportDto {
  rows?: CogsByItemGroupRowDto[];
  totalCogsDebit?: number;
  totalItemGroups?: number;
  topItemGroupName?: string | null;
  topItemGroupDebit?: number;
}

export interface CogsByItemGroupRowDto {
  itemGroupId?: string | null;
  itemGroupName?: string;
  cogsDebit?: number;
  indent?: number;
  isGroup?: boolean;
  percentageOfTotal?: number;
}

export interface CompanyResolvedItemDefaultsDto {
  companyId?: string;
  defaultWarehouseId?: string | null;
  defaultInventoryAccountId?: string | null;
  defaultIncomeAccountId?: string | null;
  defaultExpenseAccountId?: string | null;
  defaultCostCenterId?: string | null;
}

export interface CreateBatchDto {
  itemId: string;
  batchNo: string;
  manufacturingDate?: string | null;
  expiryDate?: string | null;
  shelfLifeInDays?: number | null;
  supplierBatchNo?: string | null;
  allowNegativeStock?: boolean;
  description?: string | null;
}

export interface CreateGlRepostingInputDto {
  companyId?: string;
  fromDate?: string;
  vouchers?: GlRepostVoucherDto[];
}

export interface CreateGlRepostingResultDto {
  createdCount?: number;
  skippedCount?: number;
  repostIds?: string[];
  message?: string;
}

export interface CreateItemAttributeDto {
  name?: string;
  isNumeric?: boolean;
  fromRange?: number;
  toRange?: number;
  increment?: number;
  values?: ItemAttributeValueDto[];
}

export interface CreateItemBarcodeDto {
  barcode: string;
  barcodeType?: BarcodeType;
  isDefault?: boolean;
}

export interface CreateItemCustomerDetailDto {
  customerId: string;
  refCode: string;
}

export interface CreateItemGroupDto {
  name?: string;
  parentId?: string | null;
  isGroup?: boolean;
  defaultWarehouseId?: string | null;
  defaultInventoryAccountId?: string | null;
  defaultIncomeAccountId?: string | null;
  defaultExpenseAccountId?: string | null;
  defaultSupplierId?: string | null;
}

export interface CreateItemReorderDto {
  warehouseId: string;
  warehouseGroupId?: string | null;
  warehouseReorderLevel?: number;
  warehouseReorderQty?: number;
  materialRequestType?: MaterialRequestType;
}

export interface CreateItemStandardCostDto {
  companyId?: string;
  itemId?: string;
  standardRate?: number;
  effectiveDate?: string;
}

export interface CreateItemSupplierDto {
  supplierId: string;
  supplierPartNo?: string | null;
}

export interface CreateItemVariantDto {
  attributes?: VariantAttributeDto[];
}

export interface CreatePickListDto {
  companyId?: string;
  purpose?: string;
  salesOrderId?: string | null;
  materialRequestId?: string | null;
  workOrderId?: string | null;
  customerId?: string | null;
  pickManually?: boolean;
  items?: CreatePickListItemDto[];
}

export interface CreatePickListItemDto {
  itemId?: string;
  itemName?: string | null;
  warehouseId?: string;
  warehouseName?: string | null;
  qty?: number;
  uom?: string | null;
  stockUom?: string | null;
  conversionFactor?: number;
  stockQty?: number;
  batchId?: string | null;
  productBundleItemId?: string | null;
  sourceDocumentItemId?: string | null;
  serialAndBatchBundleId?: string | null;
}

export interface CreateQiTemplateDto {
  name?: string;
  description?: string | null;
  itemId?: string | null;
  bomId?: string | null;
  parameters?: CreateQiTemplateParameterDto[] | null;
}

export interface CreateQiTemplateParameterDto {
  specification?: string;
  expectedValue?: string | null;
  minValue?: number | null;
  maxValue?: number | null;
  isNumeric?: boolean;
  formulaBased?: boolean;
  formula?: string | null;
  acceptanceCriteria?: string | null;
}

export interface CreateQualityActionResolutionDto {
  problem?: string;
  resolutionDetails?: string;
  status?: QualityActionStatus;
}

export interface CreateQualityFeedbackDto {
  companyId?: string;
  documentType?: QualityFeedbackDocumentType;
  documentName?: string;
  templateId?: string;
  remarks?: string | null;
  parameters?: CreateQualityFeedbackParameterDto[];
}

export interface CreateQualityFeedbackParameterDto {
  parameter?: string;
  rating?: number;
  remarks?: string | null;
}

export interface CreateQualityMeetingMinutesDto {
  discussion?: string;
  actionPlan?: string | null;
  assignedUserId?: string | null;
}

export interface CreateQualityReviewDto {
  qualityGoalId?: string;
  procedureId?: string | null;
  reviewDate?: string;
  actualValue?: number | null;
  notes?: string | null;
  reviewedByUserId?: string | null;
  objectives?: CreateQualityReviewObjectiveDto[];
}

export interface CreateQualityReviewObjectiveDto {
  objective?: string;
  target?: number;
  actual?: number | null;
  uom?: string | null;
  status?: QualityReviewStatus;
  notes?: string | null;
}

export interface CreateRepostItemValuationDto {
  companyId?: string;
  basedOn?: number;
  itemId?: string | null;
  warehouseId?: string | null;
  postingDate?: string;
  repostGlEntries?: boolean;
  repostOnlyAccountingLedgers?: boolean;
  recalculateValuationRate?: boolean;
  voucherType?: string | null;
  voucherId?: string | null;
}

export interface CreateStockClosingDto {
  companyId?: string;
  toDate?: string;
}

export interface CreateStockEntryDto {
  companyId: string;
  entryType: StockEntryType;
  postingDate: string;
  referenceType?: string | null;
  referenceId?: string | null;
  workOrderId?: string | null;
  jobCardId?: string | null;
  fgCompletedQty?: number;
  processLossQty?: number;
  processLossPercentage?: number;
  isFgConversion?: boolean;
  weightPerPiece?: number;
  totalAdditionalCosts?: number;
  costCenterId?: string | null;
  projectId?: string | null;
  notes?: string | null;
  isOpening?: boolean;
  isReturn?: boolean;
  items: CreateStockEntryItemDto[];
}

export interface CreateStockEntryItemDto {
  itemId: string;
  quantity: number;
  sourceWarehouseId?: string | null;
  targetWarehouseId?: string | null;
  valuationRate?: number | null;
  additionalCost?: number;
  isFinishedItem?: boolean;
  setBasicRateManually?: boolean;
  allowZeroValuationRate?: boolean;
  secondaryItemType?: string | null;
  valuationType?: SecondaryItemValuationType | null;
  bomSecondaryItemId?: string | null;
  batchId?: string | null;
  costCenterId?: string | null;
  expenseAccountId?: string | null;
  projectId?: string | null;
  materialRequestItemId?: string | null;
  conversionFactor?: number;
  uom?: string | null;
  stockUom?: string | null;
}

export interface CreateStockReservationDto {
  companyId?: string;
  itemId?: string;
  warehouseId?: string;
  voucherType?: string;
  voucherId?: string;
  voucherDetailId?: string | null;
  reservedQty?: number;
  batchId?: string | null;
}

export interface CreateTransitTransferDto {
  companyId?: string;
  sourceWarehouseId?: string;
  destinationWarehouseId?: string;
  postingDate?: string;
  notes?: string | null;
  items?: TransitTransferItemDto[];
}

export interface CreateUomDto {
  uomName?: string;
  mustBeWholeNumber?: boolean;
  category?: string | null;
}

export interface CreateUpdateBrandDto {
  name?: string;
  description?: string | null;
  defaultWarehouseId?: string | null;
  defaultIncomeAccountId?: string | null;
  defaultExpenseAccountId?: string | null;
  isActive?: boolean;
}

export interface CreateUpdateCustomsTariffNumberDto {
  companyId: string;
  tariffNumber: string;
  description?: string | null;
}

export interface CreateUpdateDeliveryStopDto {
  id?: string | null;
  customerId?: string | null;
  customerName?: string | null;
  address: string;
  customerAddress?: string | null;
  locked?: boolean;
  visited?: boolean;
  deliveryNoteId?: string | null;
  deliveryNoteNumber?: string | null;
  grandTotal?: number;
  contactName?: string | null;
  emailSentTo?: string | null;
  customerContact?: string | null;
  distance?: number;
  uom?: string | null;
  estimatedArrival?: string | null;
  latitude?: number | null;
  longitude?: number | null;
  details?: string | null;
}

export interface CreateUpdateDeliveryTripDto {
  companyId: string;
  namingSeries?: string | null;
  tripNumber: string;
  driver: string;
  driverName?: string | null;
  driverEmail?: string | null;
  driverAddress?: string | null;
  vehicle: string;
  departureTime: string;
  employeeId?: string | null;
  uom?: string | null;
  deliveryStops?: CreateUpdateDeliveryStopDto[];
}

export interface CreateUpdateItemAlternativeDto {
  companyId: string;
  itemId: string;
  alternativeItemId: string;
  twoWay?: boolean;
}

export interface CreateUpdateItemDto {
  companyId: string;
  itemCode: string;
  itemName: string;
  barcode?: string | null;
  description?: string | null;
  itemType: ItemType;
  itemGroup?: string | null;
  itemGroupId?: string | null;
  brand?: string | null;
  uom: string;
  salesUom?: string | null;
  purchaseUom?: string | null;
  variantOfId?: string | null;
  valuationMethod?: ValuationMethod;
  standardSellingPrice?: number | null;
  standardBuyingPrice?: number | null;
  taxCategoryId?: string | null;
  maintainStock?: boolean;
  hasSerialNo?: boolean;
  serialNoSeries?: string | null;
  hasBatchNo?: boolean;
  createNewBatch?: boolean;
  batchNumberSeries?: string | null;
  openingStock?: number;
  hasExpiryDate?: boolean;
  shelfLifeInDays?: number | null;
  retainSample?: boolean;
  sampleQuantity?: number;
  allowNegativeStock?: boolean;
  defaultIncomeAccountId?: string | null;
  defaultExpenseAccountId?: string | null;
  defaultInventoryAccountId?: string | null;
  grantCommission?: boolean;
  maxDiscount?: number | null;
  overBillingAllowance?: number;
  isActive?: boolean;
  reorderLevel?: number;
  reorderQty?: number;
  safetyStock?: number;
  defaultWarehouseId?: string | null;
  minOrderQty?: number;
  inspectionRequiredBeforePurchase?: boolean;
  inspectionRequiredBeforeDelivery?: boolean;
  customsTariffNumberId?: string | null;
  lhdnClassificationCode?: string | null;
  allowAlternativeItem?: boolean;
  defaultManufacturerId?: string | null;
  defaultManufacturerPartNo?: string | null;
  barcodes?: CreateItemBarcodeDto[];
  suppliers?: CreateItemSupplierDto[];
  customerDetails?: CreateItemCustomerDetailDto[];
  reorders?: CreateItemReorderDto[];
}

export interface CreateUpdateItemLeadTimeDto {
  itemId: string;
  shiftTimeInHours?: number;
  noOfWorkstations?: number;
  noOfShifts?: number;
  manufacturingTimeInMins?: number;
  dailyYield?: number;
  purchaseTimeDays?: number;
  bufferTimeDays?: number;
  suppliers?: CreateUpdateItemLeadTimeSupplierDto[];
}

export interface CreateUpdateItemLeadTimeSupplierDto {
  supplierId: string;
  purchaseTimeDays?: number;
  bufferTimeDays?: number;
  isDefault?: boolean;
}

export interface CreateUpdateItemManufacturerDto {
  companyId: string;
  itemId: string;
  manufacturerId: string;
  manufacturerPartNo: string;
  description?: string | null;
  isDefault?: boolean;
}

export interface CreateUpdateItemPriceDto {
  itemId: string;
  priceListId: string;
  priceListRate: number;
  uom?: string;
  currencyCode?: string;
  minQty?: number;
  validFrom?: string | null;
  validUpto?: string | null;
  customerId?: string | null;
  supplierId?: string | null;
  batchNo?: string | null;
}

export interface CreateUpdateManufacturerDto {
  companyId: string;
  shortName: string;
  fullName?: string | null;
  website?: string | null;
  country?: string | null;
  logoUrl?: string | null;
  notes?: string | null;
}

export interface CreateUpdateNonConformanceDto {
  companyId?: string;
  subject?: string;
  procedureId?: string | null;
  processOwner?: string | null;
  details?: string | null;
  correctiveAction?: string | null;
  preventiveAction?: string | null;
}

export interface CreateUpdatePriceListDto {
  name: string;
  currencyCode: string;
  isSelling?: boolean;
  isBuying?: boolean;
  isDefault?: boolean;
  companyId?: string | null;
}

export interface CreateUpdatePutawayRuleDto {
  companyId?: string;
  itemId?: string | null;
  itemGroupId?: string | null;
  warehouseId?: string;
  stockCapacity?: number;
  priority?: number;
  uom?: string | null;
}

export interface CreateUpdateQualityActionDto {
  companyId?: string;
  actionType?: QualityActionType;
  problemDescription?: string;
  relatedQualityGoalId?: string | null;
  relatedQualityReviewId?: string | null;
  relatedProcedureId?: string | null;
  relatedFeedbackId?: string | null;
  assignedUserId?: string | null;
  resolutions?: CreateQualityActionResolutionDto[];
}

export interface CreateUpdateQualityFeedbackTemplateDto {
  templateName?: string;
  parameters?: string[];
}

export interface CreateUpdateQualityGoalDto {
  name?: string;
  goal?: string | null;
  frequency?: string;
  targetValue?: number;
  uom?: string | null;
  responsibleUserId?: string | null;
  procedureId?: string | null;
  weekday?: string | null;
  dayOfMonth?: number | null;
  isEnabled?: boolean;
  objectives?: CreateUpdateQualityGoalObjectiveDto[];
}

export interface CreateUpdateQualityGoalObjectiveDto {
  objective?: string;
  target?: number;
  uom?: string | null;
}

export interface CreateUpdateQualityInspectionParameterGroupDto {
  groupName: string;
  description?: string | null;
  isActive?: boolean;
}

export interface CreateUpdateQualityMeetingDto {
  companyId?: string;
  meetingDate?: string;
  chairperson?: string | null;
  attendees?: string | null;
  agendas?: string[];
  minutes?: CreateQualityMeetingMinutesDto[];
}

export interface CreateUpdateQualityProcedureDto {
  name?: string;
  parentQualityProcedureId?: string | null;
  isGroup?: boolean;
  description?: string | null;
  processOwner?: string | null;
  sequence?: number;
  steps?: CreateUpdateQualityProcedureStepDto[];
}

export interface CreateUpdateQualityProcedureStepDto {
  description?: string;
  sequence?: number;
  childProcedureId?: string | null;
}

export interface CreateUpdateShipmentParcelTemplateDto {
  parcelTemplateName: string;
  length?: number;
  width?: number;
  height?: number;
  weight?: number;
  description?: string | null;
  isActive?: boolean;
}

export interface CreateUpdateUomCategoryDto {
  name: string;
}

export interface CreateUpdateWarehouseDto {
  companyId: string;
  branchId?: string | null;
  name: string;
  warehouseCode?: string | null;
  address?: string | null;
  city?: string | null;
  state?: string | null;
  postalCode?: string | null;
  country?: string | null;
  parentWarehouseId?: string | null;
  isGroup?: boolean;
  isActive?: boolean;
  warehouseType?: WarehouseType;
  defaultAccountId?: string | null;
}

export interface CreateWarehouseAccountDto {
  warehouseId: string;
  companyId: string;
  accountId: string;
  stockReceivedButNotBilledAccountId?: string | null;
  stockDeliveredButNotBilledAccountId?: string | null;
  stockAdjustmentAccountId?: string | null;
}

export interface CustomsTariffNumberDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  tariffNumber?: string;
  description?: string | null;
}

export interface DelayedItemFilterDto {
  companyId: string;
  basedOn?: string;
  fromDate?: string | null;
  toDate?: string | null;
  customerId?: string | null;
  itemGroupId?: string | null;
  salesOrderId?: string | null;
  delayedOnly?: boolean;
  searchTerm?: string | null;
}

export interface DelayedItemReportDto {
  companyId?: string;
  basedOn?: string;
  totalItems?: number;
  delayedItems?: number;
  onTimeRate?: number;
  averageDelayDays?: number;
  totalDelayedAmount?: number;
  rows?: DelayedItemRowDto[];
}

export interface DelayedItemRowDto {
  voucherType?: string;
  voucherId?: string;
  voucherNumber?: string;
  customerId?: string;
  customerName?: string;
  shippingAddress?: string | null;
  salesOrderId?: string;
  salesOrderNumber?: string;
  customerPoNumber?: string | null;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  itemGroup?: string;
  quantity?: number;
  uom?: string | null;
  rate?: number;
  amount?: number;
  expectedDeliveryDate?: string;
  actualDeliveryDate?: string;
  delayedDays?: number;
}

export interface DeliveryStopDto extends FullAuditedEntityDto<string> {
  deliveryTripId?: string;
  customerId?: string | null;
  customerName?: string | null;
  address?: string;
  customerAddress?: string | null;
  locked?: boolean;
  visited?: boolean;
  deliveryNoteId?: string | null;
  deliveryNoteNumber?: string | null;
  grandTotal?: number;
  contactName?: string | null;
  emailSentTo?: string | null;
  customerContact?: string | null;
  distance?: number;
  uom?: string | null;
  estimatedArrival?: string | null;
  latitude?: number | null;
  longitude?: number | null;
  details?: string | null;
}

export interface DeliveryTripDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  namingSeries?: string | null;
  tripNumber?: string;
  driver?: string;
  driverName?: string | null;
  driverEmail?: string | null;
  driverAddress?: string | null;
  vehicle?: string;
  departureTime?: string;
  employeeId?: string | null;
  totalDistance?: number;
  uom?: string | null;
  emailNotificationSent?: boolean;
  status?: DeliveryTripStatus;
  deliveryStops?: DeliveryStopDto[];
}

export interface EvaluateGoalDto {
  actualValue?: number;
  reviewDate?: string;
  notes?: string | null;
}

export interface EvaluateQualityReviewDto {
  actualValue?: number | null;
  notes?: string | null;
  passed?: boolean;
}

export interface ExcludedBatchQtyDto {
  batchId?: string;
  warehouseId?: string | null;
  stockQty?: number;
}

export interface FifoQueueVsQtyComparisonReportDto {
  rows?: FifoQueueVsQtyComparisonRowDto[];
}

export interface FifoQueueVsQtyComparisonRequestDto {
  companyId?: string | null;
  itemId?: string | null;
  itemGroupId?: string | null;
  warehouseId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface FifoQueueVsQtyComparisonRowDto {
  stockLedgerEntryId?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  postingDate?: string;
  postingTime?: string;
  voucherType?: string;
  voucherId?: string | null;
  voucherNo?: string;
  batchId?: string | null;
  useBatchwiseValuation?: boolean;
  actualQty?: number;
  qtyAfterTransaction?: number;
  stockQueue?: string;
  fifoQueueQty?: number;
  fifoQtyDiff?: number;
  stockValue?: number;
  fifoStockValue?: number;
  fifoValueDiff?: number;
  valuationRate?: number;
  isPrecedingRow?: boolean;
}

export interface FixSerialAndBatchBundlesInputDto {
  bundleIds?: string[];
}

export interface FixSerialAndBatchBundlesResultDto {
  cancelledCount?: number;
  restoredCount?: number;
  skippedCount?: number;
}

export interface FixUncancelledEntriesInputDto {
  voucherKeys?: CancelledVoucherKeyDto[];
}

export interface FixUncancelledEntriesResultDto {
  cancelledSleCount?: number;
  cancelledBundleCount?: number;
  repostItemValuationCreatedCount?: number;
  messages?: string[];
}

export interface GetAvailableBatchesDto {
  companyId?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  ignoreReservedStock?: boolean;
  forStockLevels?: boolean;
  toDate?: string | null;
  sameDocumentBatchQuantities?: ExcludedBatchQtyDto[] | null;
}

export interface GetBatchListDto extends PagedAndSortedResultRequestDto {
  itemId?: string | null;
  isDisabled?: boolean | null;
  filter?: string | null;
}

export interface GetBatchSplitTreeDto {
  batchId?: string | null;
  itemId?: string | null;
}

export interface GetBatchWiseBalanceRequestDto {
  companyId?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  batchId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  includeZeroBalance?: boolean;
  includeExpiredBatches?: boolean;
}

export interface GetBundleListDto extends CompanyFilteredPagedRequestDto {
  itemId?: string | null;
  warehouseId?: string | null;
  voucherType?: string | null;
}

export interface GetItemDetailsInput {
  itemId?: string;
  transactionType?: string;
  warehouseId?: string | null;
  companyId?: string | null;
  supplierId?: string | null;
  customerId?: string | null;
  priceListId?: string | null;
  transactionDate?: string | null;
  leadId?: string | null;
  prospectId?: string | null;
  currencyCode?: string | null;
  exchangeRate?: number | null;
  fromWarehouseId?: string | null;
  isMaterialRequest?: boolean;
  isMaterialTransfer?: boolean;
}

export interface GetItemLeadTimeListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  itemId?: string | null;
}

export interface GetItemListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  companyId?: string | null;
  itemType?: string | null;
  customerId?: string | null;
  supplierId?: string | null;
  hasVariants?: boolean | null;
  hasBatchNo?: boolean | null;
  hasSerialNo?: boolean | null;
  maintainStock?: boolean | null;
}

export interface GetItemPriceListDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  itemId?: string | null;
  priceListId?: string | null;
  customerId?: string | null;
  supplierId?: string | null;
  filter?: string | null;
}

export interface GetItemRateRequestDto {
  itemId: string;
  priceListId: string;
  qty?: number;
  transactionDate?: string | null;
  customerId?: string | null;
  supplierId?: string | null;
  batchNo?: string | null;
  uom?: string | null;
  stockUom?: string | null;
  conversionFactor?: number;
}

export interface GetItemStandardCostListDto extends CompanyFilteredPagedRequestDto {
  itemId?: string | null;
}

export interface GetItemsAvailabilityInput {
  itemIds?: string[];
  warehouseId?: string | null;
}

export interface GetProductBundleBalanceRequestDto {
  companyId?: string | null;
  parentItemId?: string | null;
  warehouseId?: string | null;
}

export interface GetQualityInspectionParameterGroupListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
}

export interface GetSerialNoListDto extends PagedAndSortedResultRequestDto {
  itemId?: string | null;
  warehouseId?: string | null;
  filter?: string | null;
  status?: SerialNoStatus | null;
  ignoreSerialNos?: string[] | null;
}

export interface GetShipmentParcelTemplateListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
}

export interface GetStockBalanceReportRequestDto {
  companyId?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  showDimensionWiseStock?: boolean;
  excludeZeroStock?: boolean;
}

export interface GetStockBalanceRequestDto extends PagedAndSortedResultRequestDto {
  itemId?: string | null;
  warehouseId?: string | null;
  excludeZeroStock?: boolean;
}

export interface GetStockReservationListDto extends CompanyFilteredPagedRequestDto {
  itemId?: string | null;
  warehouseId?: string | null;
  voucherId?: string | null;
  status?: string | null;
}

export interface GetStopsFromDeliveryNotesInput {
  companyId: string;
  deliveryNoteIds: string[];
}

export interface GetUomListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  isEnabled?: boolean | null;
}

export interface GetWarehouseListDto extends PagedAndSortedResultRequestDto {
  filter?: string | null;
  companyId?: string | null;
}

export interface GlRepostVoucherDto {
  voucherType?: string;
  voucherId?: string;
}

export interface HoldingPickListDto {
  pickListId?: string;
  pickListNumber?: string | null;
  status?: string;
  warehouseId?: string;
  holdingQty?: number;
}

export interface IncorrectBalanceQtyReportDto {
  rows?: IncorrectBalanceQtyRowDto[];
}

export interface IncorrectBalanceQtyRequestDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  precision?: number;
}

export interface IncorrectBalanceQtyRowDto {
  stockLedgerEntryId?: string;
  postingDate?: string;
  voucherType?: string;
  voucherId?: string | null;
  voucherNo?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  expectedBalanceQty?: number;
  actualBalanceQty?: number;
  difference?: number;
}

export interface IncorrectSerialAndBatchBundleReportDto {
  rows?: IncorrectSerialAndBatchBundleRowDto[];
}

export interface IncorrectSerialAndBatchBundleRequestDto {
  companyId?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  voucherType?: string | null;
  postingDate?: string | null;
}

export interface IncorrectSerialAndBatchBundleRowDto {
  bundleId?: string;
  companyId?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  voucherType?: string;
  voucherId?: string;
  voucherNo?: string;
  voucherDetailId?: string | null;
  isCancelled?: boolean;
  issueType?: string;
}

export interface IncorrectSerialNoValuationReportDto {
  rows?: IncorrectSerialNoValuationRowDto[];
}

export interface IncorrectSerialNoValuationRequestDto {
  companyId?: string | null;
  itemId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface IncorrectSerialNoValuationRowDto {
  companyId?: string | null;
  stockLedgerEntryId?: string | null;
  postingDate?: string | null;
  postingTime?: string | null;
  voucherType?: string;
  voucherId?: string | null;
  voucherNo?: string;
  itemId?: string | null;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string | null;
  warehouseName?: string;
  serialNoId?: string | null;
  serialNoNumber?: string;
  qty?: number;
  valuationRate?: number;
  isTotalRow?: boolean;
  isBalanceRow?: boolean;
}

export interface IncorrectStockValueReportDto {
  companyId?: string;
  accountId?: string;
  resolvedFromDate?: string | null;
  rows?: IncorrectStockValueRowDto[];
}

export interface IncorrectStockValueRequestDto {
  companyId?: string;
  accountId?: string;
  fromDate?: string | null;
}

export interface IncorrectStockValueRowDto {
  stockLedgerEntryId?: string;
  postingDate?: string;
  postingTime?: string;
  voucherType?: string;
  voucherId?: string | null;
  voucherNo?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  expectedStockValue?: number;
  stockValue?: number;
  differenceValue?: number;
}

export interface InventoryAgingBucketDto {
  label?: string;
  itemCount?: number;
  stockValue?: number;
  percentage?: number;
}

export interface InventoryAgingItemDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  quantity?: number;
  valuationRate?: number;
  stockValue?: number;
  lastMovementDate?: string | null;
  ageDays?: number;
  ageBucket?: string;
}

export interface InventoryAgingReportDto {
  asOfDate?: string;
  totalItems?: number;
  totalStockValue?: number;
  slowMovingValue?: number;
  deadStockValue?: number;
  slowMovingCount?: number;
  deadStockCount?: number;
  buckets?: InventoryAgingBucketDto[];
  items?: InventoryAgingItemDto[];
}

export interface InventoryAgingRequestDto {
  companyId?: string;
  slowMovingDays?: number;
  deadStockDays?: number;
}

export interface InventoryTurnoverItemDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  consumedQty?: number;
  consumedValue?: number;
  currentStockQty?: number;
  currentStockValue?: number;
  turnoverRatio?: number;
  daysToSell?: number;
  category?: string;
}

export interface InventoryTurnoverReportDto {
  fromDate?: string;
  toDate?: string;
  periodDays?: number;
  totalItems?: number;
  fastMovingCount?: number;
  slowMovingCount?: number;
  deadStockCount?: number;
  totalStockValue?: number;
  totalConsumedValue?: number;
  items?: InventoryTurnoverItemDto[];
}

export interface ItemAlternativeDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  itemId?: string;
  itemCode?: string | null;
  itemName?: string | null;
  alternativeItemId?: string;
  alternativeItemCode?: string | null;
  alternativeItemName?: string | null;
  twoWay?: boolean;
}

export interface ItemAttributeDto extends EntityDto<string> {
  name?: string;
  isNumeric?: boolean;
  fromRange?: number;
  toRange?: number;
  increment?: number;
  values?: ItemAttributeValueDto[];
}

export interface ItemAttributeValueDto {
  value?: string;
  abbreviation?: string;
}

export interface ItemAvailabilityDto {
  itemId?: string;
  actualQty?: number;
  reservedQty?: number;
  orderedQty?: number;
  projectedQty?: number;
  availableQty?: number;
}

export interface ItemBarcodeDto extends EntityDto<string> {
  barcode?: string;
  barcodeType?: BarcodeType;
  isDefault?: boolean;
}

export interface ItemCustomerDetailDto extends EntityDto<string> {
  customerId?: string;
  refCode?: string;
}

export interface ItemDetailsDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  uom?: string;
  stockUom?: string;
  conversionFactor?: number;
  isStockItem?: boolean;
  hasBatchNo?: boolean;
  hasSerialNo?: boolean;
  itemGroup?: string | null;
  rate?: number;
  warehouseId?: string | null;
  incomeAccountId?: string | null;
  expenseAccountId?: string | null;
  actualQty?: number;
  projectedQty?: number;
  reservedQty?: number;
  availableQty?: number;
  companyTotalStock?: number;
  lastPurchaseRate?: number;
  minOrderQty?: number;
  defaultSupplierId?: string | null;
  defaultDiscountPercentage?: number;
  valuationRate?: number;
  blanketOrderId?: string | null;
  blanketOrderNumber?: string | null;
  blanketOrderRate?: number | null;
  blanketOrderRemainingQty?: number | null;
}

export interface ItemDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  itemCode?: string;
  itemName?: string;
  barcode?: string | null;
  description?: string | null;
  itemType?: ItemType;
  itemGroup?: string | null;
  itemGroupId?: string | null;
  brand?: string | null;
  uom?: string;
  salesUom?: string | null;
  purchaseUom?: string | null;
  valuationMethod?: ValuationMethod;
  standardSellingPrice?: number | null;
  standardBuyingPrice?: number | null;
  taxCategoryId?: string | null;
  maintainStock?: boolean;
  defaultIncomeAccountId?: string | null;
  defaultExpenseAccountId?: string | null;
  defaultInventoryAccountId?: string | null;
  grantCommission?: boolean;
  maxDiscount?: number | null;
  overBillingAllowance?: number;
  isActive?: boolean;
  reorderLevel?: number;
  reorderQty?: number;
  safetyStock?: number;
  defaultWarehouseId?: string | null;
  minOrderQty?: number;
  inspectionRequiredBeforePurchase?: boolean;
  inspectionRequiredBeforeDelivery?: boolean;
  customsTariffNumberId?: string | null;
  lhdnClassificationCode?: string | null;
  allowAlternativeItem?: boolean;
  defaultManufacturerId?: string | null;
  defaultManufacturerPartNo?: string | null;
  totalStockQty?: number;
  isLowStock?: boolean;
  hasSerialNo?: boolean;
  hasBatchNo?: boolean;
  createNewBatch?: boolean;
  batchNumberSeries?: string | null;
  hasExpiryDate?: boolean;
  shelfLifeInDays?: number | null;
  retainSample?: boolean;
  sampleQuantity?: number;
  hasVariants?: boolean;
  variantOfId?: string | null;
  defaultBomId?: string | null;
  leadTimeDays?: number;
  barcodes?: ItemBarcodeDto[];
  suppliers?: ItemSupplierDto[];
  customerDetails?: ItemCustomerDetailDto[];
  reorders?: ItemReorderDto[];
}

export interface ItemGroupDto extends EntityDto<string> {
  name?: string;
  parentId?: string | null;
  isGroup?: boolean;
  defaultWarehouseId?: string | null;
  defaultInventoryAccountId?: string | null;
  defaultIncomeAccountId?: string | null;
  defaultExpenseAccountId?: string | null;
  defaultSupplierId?: string | null;
}

export interface ItemLeadTimeDto extends FullAuditedEntityDto<string> {
  itemId?: string;
  itemCode?: string | null;
  itemName?: string | null;
  stockUom?: string | null;
  shiftTimeInHours?: number;
  noOfWorkstations?: number;
  noOfShifts?: number;
  totalWorkstationTime?: number;
  manufacturingTimeInMins?: number;
  dailyYield?: number;
  noOfUnitsProduced?: number;
  capacityPerDay?: number;
  purchaseTimeDays?: number;
  bufferTimeDays?: number;
  suppliers?: ItemLeadTimeSupplierDto[];
}

export interface ItemLeadTimeSupplierDto extends FullAuditedEntityDto<string> {
  itemLeadTimeId?: string;
  supplierId?: string;
  supplierName?: string | null;
  purchaseTimeDays?: number;
  bufferTimeDays?: number;
  isDefault?: boolean;
}

export interface ItemManufacturerDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  itemId?: string;
  itemCode?: string | null;
  itemName?: string | null;
  manufacturerId?: string;
  manufacturerShortName?: string | null;
  manufacturerPartNo?: string;
  description?: string | null;
  isDefault?: boolean;
}

export interface ItemMovementEntryDto {
  postingDate?: string;
  warehouseName?: string;
  quantityChange?: number;
  balanceQuantity?: number;
  valuationRate?: number;
  voucherType?: string;
  voucherId?: string | null;
  isInward?: boolean;
}

export interface ItemMovementHistoryDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  totalInward?: number;
  totalOutward?: number;
  currentBalance?: number;
  entries?: ItemMovementEntryDto[];
}

export interface ItemPriceDto extends AuditedEntityDto<string> {
  itemId?: string;
  itemCode?: string | null;
  itemName?: string | null;
  priceListId?: string;
  priceListName?: string | null;
  priceListRate?: number;
  uom?: string;
  currencyCode?: string;
  minQty?: number;
  validFrom?: string | null;
  validUpto?: string | null;
  customerId?: string | null;
  customerName?: string | null;
  supplierId?: string | null;
  supplierName?: string | null;
  batchNo?: string | null;
  isAutoInserted?: boolean;
}

export interface ItemPriceHistoryDto {
  id?: string;
  priceListName?: string | null;
  rate?: number;
  currency?: string;
  validFrom?: string | null;
  validUpto?: string | null;
  isSelling?: boolean;
  isBuying?: boolean;
  partyName?: string | null;
  uom?: string | null;
  createdAt?: string;
}

export interface ItemPriceStockFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  itemGroupId?: string | null;
  sellingPriceListId?: string | null;
  buyingPriceListId?: string | null;
  searchTerm?: string | null;
  inStockOnly?: boolean;
}

export interface ItemPriceStockReportDto {
  rows?: ItemPriceStockRowDto[];
  totalItems?: number;
  totalStockAvailable?: number;
  totalStockValue?: number;
  totalSellingValue?: number;
}

export interface ItemPriceStockRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  brand?: string | null;
  itemGroup?: string | null;
  stockUom?: string | null;
  warehouseId?: string | null;
  warehouseName?: string | null;
  stockAvailable?: number;
  buyingPriceListName?: string | null;
  buyingRate?: number;
  sellingPriceListName?: string | null;
  sellingRate?: number;
  valuationRate?: number;
  stockValue?: number;
}

export interface ItemRateResultDto {
  rate?: number;
  itemPriceId?: string | null;
  source?: string | null;
  matchedUom?: string | null;
}

export interface ItemReorderDto extends EntityDto<string> {
  warehouseId?: string;
  warehouseGroupId?: string | null;
  warehouseReorderLevel?: number;
  warehouseReorderQty?: number;
  materialRequestType?: MaterialRequestType;
}

export interface ItemShortageChartItemDto {
  itemCode?: string;
  projectedQty?: number;
}

export interface ItemShortageReportDto {
  companyId?: string;
  companyName?: string;
  rows?: ItemShortageReportRowDto[];
  chartData?: ItemShortageChartItemDto[];
  totalShortageItems?: number;
  totalProjectedDeficit?: number;
  totalActualQty?: number;
  totalOrderedQty?: number;
  totalPlannedQty?: number;
  totalReservedQty?: number;
}

export interface ItemShortageReportRequestDto {
  companyId?: string;
  warehouseId?: string | null;
  searchText?: string | null;
}

export interface ItemShortageReportRowDto {
  warehouseId?: string;
  warehouseName?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  actualQty?: number;
  orderedQty?: number;
  plannedQty?: number;
  reservedQty?: number;
  reservedQtyForProduction?: number;
  projectedQty?: number;
  companyId?: string;
  companyName?: string;
}

export interface ItemStandardCostDto extends EntityDto<string> {
  companyId?: string;
  itemId?: string;
  standardRate?: number;
  effectiveDate?: string;
  previousRate?: number | null;
  status?: number;
  revaluationStockReconciliationId?: string | null;
  creationTime?: string;
}

export interface ItemStockMovementDto {
  postingDate?: string;
  warehouseName?: string;
  quantityChange?: number;
  valuationRate?: number;
  balanceQty?: number;
  balanceValue?: number;
  voucherType?: string;
  voucherId?: string | null;
}

export interface ItemSupplierDto extends EntityDto<string> {
  supplierId?: string;
  supplierPartNo?: string | null;
}

export interface ItemTransactionSummaryDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  purchaseOrderCount?: number;
  totalPurchasedQty?: number;
  totalPurchasedValue?: number;
  lastPurchaseRate?: number | null;
  lastPurchaseDate?: string | null;
  salesOrderCount?: number;
  totalSoldQty?: number;
  totalSoldValue?: number;
  averageSellingRate?: number | null;
  lastSaleDate?: string | null;
  currentStock?: number;
  reorderLevel?: number;
  isLowStock?: boolean;
  daysOfStockRemaining?: number;
}

export interface ItemVariantDetailsFilterDto {
  templateItemId?: string | null;
  warehouseId?: string | null;
}

export interface ItemVariantDetailsReportDto {
  templateItemId?: string | null;
  templateItemCode?: string;
  templateItemName?: string;
  attributeNames?: string[];
  rows?: ItemVariantDetailsRowDto[];
}

export interface ItemVariantDetailsRowDto {
  variantId?: string;
  variantCode?: string;
  variantName?: string;
  attributes?: Record<string, string>;
  avgBuyingPrice?: number;
  avgSellingPrice?: number;
  currentStock?: number;
  inProduction?: number;
  openOrders?: number;
  currency?: string;
}

export interface ItemVariantDto {
  id?: string;
  itemCode?: string;
  itemName?: string;
  isActive?: boolean;
  standardSellingPrice?: number | null;
  standardBuyingPrice?: number | null;
}

export interface ItemWhereUsedDto {
  bomId?: string;
  bomNumber?: string;
  fgItemCode?: string;
  fgItemName?: string;
  quantityPerUnit?: number;
  bomQuantity?: number;
}

export interface ItemWhereUsedReportDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  rows?: ItemWhereUsedRowDto[];
  totalWhereUsedCount?: number;
  totalReferencesCount?: number;
}

export interface ItemWhereUsedRequestDto {
  itemId?: string;
  companyId?: string | null;
  section?: string | null;
}

export interface ItemWhereUsedRowDto {
  section?: string;
  referenceType?: string;
  documentType?: string;
  documentName?: string;
  documentId?: string | null;
  relatedItemId?: string | null;
  relatedItemCode?: string | null;
  relatedItemName?: string | null;
  quantity?: number | null;
  uom?: string | null;
  stockQuantity?: number | null;
  stockUom?: string | null;
  companyId?: string | null;
  companyName?: string | null;
  isDefault?: boolean | null;
  isActive?: boolean | null;
  details?: string | null;
}

export interface ItemWiseConsumptionReportDto {
  fromDate?: string;
  toDate?: string;
  rows?: ItemWiseConsumptionRowDto[];
  totalItems?: number;
  grandTotalConsumedQty?: number;
  grandTotalConsumedAmount?: number;
  grandTotalDeliveredQty?: number;
  grandTotalDeliveredAmount?: number;
  grandTotalQty?: number;
  grandTotalAmount?: number;
}

export interface ItemWiseConsumptionRequestDto {
  fromDate?: string;
  toDate?: string;
  companyId?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  supplierId?: string | null;
  searchText?: string | null;
}

export interface ItemWiseConsumptionRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  stockUom?: string;
  consumedQty?: number;
  consumedAmount?: number;
  deliveredQty?: number;
  deliveredAmount?: number;
  totalQty?: number;
  totalAmount?: number;
  suppliers?: string | null;
}

export interface ItemsToBeRequestedFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemGroupId?: string | null;
  searchTerm?: string | null;
}

export interface ItemsToBeRequestedItemDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  itemGroup?: string;
  itemGroupId?: string | null;
  uom?: string | null;
  warehouseId?: string;
  warehouseName?: string;
  companyId?: string | null;
  actualQty?: number;
  indentedQty?: number;
  reservedQty?: number;
  orderedQty?: number;
  plannedQty?: number;
  reservedQtyForProduction?: number;
  projectedQty?: number;
  shortfallQty?: number;
  reorderLevel?: number;
  safetyStock?: number;
  standardBuyingPrice?: number;
  estimatedShortfallCost?: number;
  defaultMaterialRequestType?: string;
}

export interface ItemsToBeRequestedReportDto {
  companyId?: string | null;
  warehouseId?: string | null;
  totalShortfallQty?: number;
  totalDeficitItems?: number;
  totalEstimatedCost?: number;
  items?: ItemsToBeRequestedItemDto[];
}

export interface ItemwiseRecommendedReorderLevelFilterDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  itemGroupId?: string | null;
  brand?: string | null;
  searchText?: string | null;
}

export interface ItemwiseRecommendedReorderLevelReportDto {
  rows?: ItemwiseRecommendedReorderLevelRowDto[];
  totalItems?: number;
  underConfiguredCount?: number;
  overConfiguredCount?: number;
  totalAvgDailyOutgoing?: number;
}

export interface ItemwiseRecommendedReorderLevelRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  itemGroup?: string | null;
  brand?: string | null;
  description?: string | null;
  safetyStock?: number;
  leadTimeDays?: number;
  consumedQty?: number;
  deliveredQty?: number;
  totalOutgoing?: number;
  avgDailyOutgoing?: number;
  currentReorderLevel?: number;
  recommendedReorderLevel?: number;
  variance?: number;
  status?: string;
}

export interface LandedCostReportDto {
  totalVouchersCount?: number;
  totalLandedCost?: number;
  totalReceiptsAffected?: number;
  rows?: LandedCostReportRowDto[];
}

export interface LandedCostReportFilterDto {
  companyId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  receiptDocumentType?: string | null;
  receiptDocumentNo?: string | null;
  status?: DocumentStatus | null;
  searchTerm?: string | null;
}

export interface LandedCostReportRowDto {
  landedCostVoucherId?: string;
  landedCostVoucherNo?: string;
  postingDate?: string;
  status?: DocumentStatus;
  distributionMethod?: LandedCostDistributionMethod;
  totalLandedCost?: number;
  receiptDocumentType?: string;
  receiptDocumentId?: string;
  receiptDocumentNo?: string;
  supplierId?: string | null;
  supplierName?: string | null;
  receiptTotalAmount?: number;
  allocatedCharges?: number;
  itemCount?: number;
  chargesSummary?: string;
  itemsSummary?: string;
}

export interface ManufactureItemLineDto {
  itemId?: string;
  itemName?: string;
  requiredQty?: number;
  stockUom?: string | null;
  rate?: number;
  sourceWarehouseId?: string | null;
  targetWarehouseId?: string | null;
  isRawMaterial?: boolean;
}

export interface ManufactureItemsDto {
  workOrderId?: string;
  bomId?: string;
  produceQty?: number;
  fgItemId?: string;
  fgWarehouseId?: string | null;
  sourceWarehouseId?: string | null;
  items?: ManufactureItemLineDto[];
}

export interface ManufacturerDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  shortName?: string;
  fullName?: string | null;
  website?: string | null;
  country?: string | null;
  logoUrl?: string | null;
  notes?: string | null;
}

export interface MapRawMaterialsToFinishedGoodsInput {
  mappings: RawMaterialFgMappingItemInput[];
}

export interface MaterialRequestItemLineDto {
  itemId?: string;
  itemName?: string | null;
  quantity?: number;
  uom?: string | null;
  conversionFactor?: number;
  warehouseId?: string | null;
  materialRequestItemId?: string;
  jobCardItemId?: string | null;
}

export interface MaterialRequestItemsForSeDto {
  materialRequestId?: string;
  materialRequestNumber?: string | null;
  suggestedPurpose?: string;
  sourceWarehouseId?: string | null;
  targetWarehouseId?: string | null;
  workOrderId?: string | null;
  jobCardId?: string | null;
  bomId?: string | null;
  fgCompletedQty?: number;
  fromBom?: boolean;
  items?: MaterialRequestItemLineDto[];
}

export interface MoveBatchDto {
  batchId: string;
  sourceWarehouseId: string;
  targetWarehouseId: string;
  quantity?: number;
  description?: string | null;
}

export interface MoveBatchResultDto {
  batchId?: string;
  stockEntryId?: string;
  stockEntryNumber?: string | null;
}

export interface NegativeBatchFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  batchId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  searchTerm?: string | null;
}

export interface NegativeBatchReportDto {
  fromDate?: string | null;
  toDate?: string | null;
  rows?: NegativeBatchRowDto[];
  totalIncidents?: number;
  distinctNegativeBatches?: number;
}

export interface NegativeBatchRowDto {
  postingDateTime?: string;
  batchId?: string;
  batchNo?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  previousQty?: number;
  transactionQty?: number;
  qtyAfterTransaction?: number;
  voucherType?: string;
  voucherId?: string | null;
  voucherNo?: string;
}

export interface NonConformanceDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  subject?: string;
  procedureId?: string | null;
  processOwner?: string | null;
  details?: string | null;
  correctiveAction?: string | null;
  preventiveAction?: string | null;
  status?: NonConformanceStatus;
  resolutionDate?: string | null;
}

export interface PendingTransferDto {
  pickListItemId?: string;
  itemId?: string;
  warehouseId?: string;
  pendingQty?: number;
  batchId?: string | null;
}

export interface PendingTransitTransferDto {
  stockEntryId?: string;
  entryNumber?: string;
  postingDate?: string;
  sourceWarehouseId?: string;
  sourceWarehouseName?: string | null;
  totalQuantity?: number;
  itemCount?: number;
}

export interface PickAllocationDto {
  itemId?: string;
  warehouseId?: string;
  requestedQty?: number;
  allocatedQty?: number;
  shortageQty?: number;
}

export interface PickAllocationResultDto {
  hasShortage?: boolean;
  allocations?: PickAllocationDto[];
}

export interface PickListDto extends EntityDto<string> {
  companyId?: string;
  pickListNumber?: string | null;
  purpose?: string;
  salesOrderId?: string | null;
  salesOrderNumber?: string | null;
  customerId?: string | null;
  customerName?: string | null;
  pickManually?: boolean;
  status?: number;
  isFullyTransferred?: boolean;
  isPartiallyTransferred?: boolean;
  deliveryStatus?: string | null;
  perDelivered?: number;
  isFullyDelivered?: boolean;
  isPartiallyDelivered?: boolean;
  items?: PickListItemDto[];
  creationTime?: string;
}

export interface PickListItemDto {
  id?: string;
  itemId?: string;
  itemName?: string | null;
  warehouseId?: string;
  warehouseName?: string | null;
  qty?: number;
  uom?: string | null;
  stockUom?: string | null;
  conversionFactor?: number;
  stockQty?: number;
  transferredQty?: number;
  deliveredQty?: number;
  pendingQty?: number;
  stockReservedQty?: number;
  productBundleItemId?: string | null;
  sourceDocumentItemId?: string | null;
  serialAndBatchBundleId?: string | null;
}

export interface PickListOrderMappingDto {
  companyId?: string;
  customerId?: string;
  salesOrderId?: string;
  items?: CreatePickListItemDto[];
}

export interface PriceListDto extends AuditedEntityDto<string> {
  name?: string;
  priceListName?: string;
  currencyCode?: string;
  isSelling?: boolean;
  isBuying?: boolean;
  isDefault?: boolean;
  isActive?: boolean;
  companyId?: string | null;
}

export interface ProductBundleBalanceReportDto {
  rows?: ProductBundleBalanceRowDto[];
}

export interface ProductBundleBalanceRowDto {
  indent?: number;
  parentItemId?: string | null;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  uom?: string | null;
  warehouseId?: string;
  warehouseName?: string;
  companyId?: string | null;
  actualQty?: number;
  minimumQty?: number;
  bundleQty?: number;
}

export interface PutawayRuleDto extends EntityDto<string> {
  companyId?: string;
  itemId?: string | null;
  itemGroupId?: string | null;
  warehouseId?: string;
  stockCapacity?: number;
  availableCapacity?: number | null;
  priority?: number;
  uom?: string | null;
  isEnabled?: boolean;
}

export interface QiTemplateDto extends EntityDto<string> {
  name?: string;
  description?: string | null;
  itemId?: string | null;
  bomId?: string | null;
  isEnabled?: boolean;
  parameterCount?: number;
  parameters?: QiTemplateParameterDto[];
}

export interface QiTemplateParameterDto extends EntityDto<string> {
  specification?: string;
  expectedValue?: string | null;
  minValue?: number | null;
  maxValue?: number | null;
  isNumeric?: boolean;
  formulaBased?: boolean;
  formula?: string | null;
  acceptanceCriteria?: string | null;
}

export interface QualityActionDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  actionType?: QualityActionType;
  problemDescription?: string;
  resolution?: string | null;
  status?: QualityActionStatus;
  relatedQualityGoalId?: string | null;
  relatedQualityReviewId?: string | null;
  relatedProcedureId?: string | null;
  relatedFeedbackId?: string | null;
  assignedUserId?: string | null;
  resolutions?: QualityActionResolutionDto[];
}

export interface QualityActionResolutionDto extends EntityDto<string> {
  qualityActionId?: string;
  problem?: string;
  resolutionDetails?: string;
  status?: QualityActionStatus;
}

export interface QualityFeedbackDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  documentType?: QualityFeedbackDocumentType;
  documentName?: string;
  templateId?: string;
  remarks?: string | null;
  parameters?: QualityFeedbackParameterDto[];
}

export interface QualityFeedbackParameterDto extends EntityDto<string> {
  qualityFeedbackId?: string;
  parameter?: string;
  rating?: number;
  remarks?: string | null;
}

export interface QualityFeedbackTemplateDto extends FullAuditedEntityDto<string> {
  templateName?: string;
  parameters?: QualityFeedbackTemplateParameterDto[];
}

export interface QualityFeedbackTemplateParameterDto extends EntityDto<string> {
  qualityFeedbackTemplateId?: string;
  parameter?: string;
}

export interface QualityGoalDto extends FullAuditedEntityDto<string> {
  name?: string;
  goal?: string | null;
  frequency?: string;
  targetValue?: number;
  uom?: string | null;
  responsibleUserId?: string | null;
  procedureId?: string | null;
  weekday?: string | null;
  dayOfMonth?: number | null;
  isEnabled?: boolean;
  objectives?: QualityGoalObjectiveDto[];
}

export interface QualityGoalObjectiveDto extends EntityDto<string> {
  qualityGoalId?: string;
  objective?: string;
  target?: number;
  uom?: string | null;
}

export interface QualityInspectionItemSummaryDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  totalInspected?: number;
  acceptedCount?: number;
  rejectedCount?: number;
}

export interface QualityInspectionParameterGroupDto extends FullAuditedEntityDto<string> {
  groupName?: string;
  description?: string | null;
  isActive?: boolean;
}

export interface QualityInspectionStatusSummaryDto {
  status?: string;
  count?: number;
  percentage?: number;
}

export interface QualityInspectionSummaryReportDto {
  rows?: QualityInspectionSummaryRowDto[];
  totalInspections?: number;
  acceptedCount?: number;
  rejectedCount?: number;
  draftCount?: number;
  acceptanceRate?: number;
  statusSummaries?: QualityInspectionStatusSummaryDto[];
  itemSummaries?: QualityInspectionItemSummaryDto[];
}

export interface QualityInspectionSummaryRequestDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  status?: InspectionStatus | null;
  itemId?: string | null;
  inspectionType?: InspectionType | null;
  inspectedById?: string | null;
}

export interface QualityInspectionSummaryRowDto {
  id?: string;
  inspectionNumber?: string | null;
  inspectionDate?: string;
  status?: InspectionStatus;
  statusName?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  sampleSize?: number;
  inspectionType?: InspectionType;
  inspectionTypeName?: string;
  referenceType?: string | null;
  referenceId?: string | null;
  inspectedById?: string | null;
  inspectedByName?: string;
  remarks?: string | null;
}

export interface QualityMeetingAgendaDto extends EntityDto<string> {
  qualityMeetingId?: string;
  agenda?: string;
}

export interface QualityMeetingDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  meetingDate?: string;
  chairperson?: string | null;
  attendees?: string | null;
  status?: QualityMeetingStatus;
  agendas?: QualityMeetingAgendaDto[];
  minutes?: QualityMeetingMinutesDto[];
}

export interface QualityMeetingMinutesDto extends EntityDto<string> {
  qualityMeetingId?: string;
  discussion?: string;
  actionPlan?: string | null;
  assignedUserId?: string | null;
}

export interface QualityProcedureDto extends FullAuditedEntityDto<string> {
  name?: string;
  parentQualityProcedureId?: string | null;
  isGroup?: boolean;
  description?: string | null;
  processOwner?: string | null;
  sequence?: number;
  steps?: QualityProcedureStepDto[];
}

export interface QualityProcedureStepDto extends EntityDto<string> {
  qualityProcedureId?: string;
  description?: string;
  sequence?: number;
  childProcedureId?: string | null;
}

export interface QualityReviewDto extends FullAuditedEntityDto<string> {
  qualityGoalId?: string;
  procedureId?: string | null;
  reviewDate?: string;
  actualValue?: number | null;
  status?: QualityReviewStatus;
  notes?: string | null;
  reviewedByUserId?: string | null;
  objectives?: QualityReviewObjectiveDto[];
}

export interface QualityReviewObjectiveDto extends EntityDto<string> {
  qualityReviewId?: string;
  objective?: string;
  target?: number;
  actual?: number | null;
  uom?: string | null;
  status?: QualityReviewStatus;
  notes?: string | null;
}

export interface QuickStockBalanceDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  uom?: string;
  warehouseId?: string;
  warehouseName?: string;
  asOfDate?: string;
  qty?: number;
  value?: number;
  valuationRate?: number;
  matchedBarcode?: string | null;
  barcodes?: string[];
}

export interface QuickStockBalanceRequestDto {
  warehouseId?: string;
  date?: string | null;
  itemId?: string | null;
  barcode?: string | null;
}

export interface RawMaterialFgMappingItemInput {
  entryId: string;
  fgSerialNo?: string | null;
  fgBatchNo?: string | null;
}

export interface RawMaterialMappingItemDto {
  entryId?: string;
  bundleId?: string;
  itemId?: string;
  itemName?: string | null;
  serialNo?: string | null;
  batchId?: string | null;
  batchNo?: string | null;
  quantity?: number;
  fgSerialNo?: string | null;
  fgBatchNo?: string | null;
  isMapped?: boolean;
}

export interface ReconcileBatchStockInputDto {
  items?: ReconcileBatchStockItemDto[];
}

export interface ReconcileBatchStockItemDto {
  itemId?: string;
  warehouseId?: string;
}

export interface ReconcileBatchStockResultDto {
  updatedCount?: number;
  message?: string;
}

export interface ReorderSuggestionDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  currentReorderLevel?: number;
  suggestedReorderLevel?: number;
  suggestedReorderQty?: number;
  suggestedSafetyStock?: number;
  avgDailyConsumption?: number;
  currentStock?: number;
  daysOfStockRemaining?: number;
  leadTimeDays?: number;
  isUnderstocked?: boolean;
  isOverstocked?: boolean;
}

export interface RepostItemValuationDto extends EntityDto<string> {
  companyId?: string;
  basedOn?: number;
  itemId?: string | null;
  warehouseId?: string | null;
  postingDate?: string;
  status?: number;
  repostGlEntries?: boolean;
  repostOnlyAccountingLedgers?: boolean;
  recalculateValuationRate?: boolean;
  totalAffectedEntries?: number;
  currentIndex?: number;
  errorLog?: string | null;
  voucherType?: string | null;
  voucherId?: string | null;
  isDeduplicated?: boolean;
  creationTime?: string;
}

export interface RepostItemValuationSummaryDto {
  companyId?: string;
  queuedCount?: number;
  inProgressCount?: number;
  completedCount?: number;
  failedCount?: number;
  skippedCount?: number;
  cancelledCount?: number;
  totalEntriesProcessed?: number;
  lastProcessedDate?: string | null;
}

export interface RequestedItemsToTransferFilterDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  searchText?: string | null;
}

export interface RequestedItemsToTransferReportDto {
  rows?: RequestedItemsToTransferRowDto[];
  totalRequests?: number;
  totalItems?: number;
  totalQtyToTransfer?: number;
}

export interface RequestedItemsToTransferRowDto {
  materialRequestId?: string;
  requestNumber?: string;
  requestDate?: string;
  requiredByDate?: string | null;
  requestType?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  uom?: string;
  requestedQty?: number;
  transferredQty?: number;
  qtyToTransfer?: number;
  completionPercent?: number;
  sourceWarehouseId?: string | null;
  sourceWarehouseName?: string | null;
  targetWarehouseId?: string | null;
  targetWarehouseName?: string | null;
  workOrderId?: string | null;
  jobCardId?: string | null;
}

export interface ReservedStockFilterDto {
  companyId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  voucherType?: string | null;
  status?: string | null;
  searchTerm?: string | null;
}

export interface ReservedStockReportDto {
  fromDate?: string;
  toDate?: string;
  rows?: ReservedStockRowDto[];
  totalEntries?: number;
  totalReservedQty?: number;
  totalDeliveredQty?: number;
  totalTransferredQty?: number;
  totalConsumedQty?: number;
  totalAvailableQty?: number;
}

export interface ReservedStockRowDto {
  stockReservationEntryId?: string;
  date?: string;
  warehouseId?: string;
  warehouseName?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  stockUom?: string | null;
  voucherQty?: number;
  reservedQty?: number;
  deliveredQty?: number;
  transferredQty?: number;
  consumedQty?: number;
  availableQtyToReserve?: number;
  voucherType?: string;
  voucherId?: string;
  fromVoucherType?: string | null;
  fromVoucherId?: string | null;
  status?: string;
  batchId?: string | null;
  batchNo?: string | null;
}

export interface ResolveNonConformanceDto {
  correctiveAction?: string | null;
  preventiveAction?: string | null;
}

export interface ResolveQualityActionDto {
  resolution?: string;
}

export interface SerialAndBatchBundleDto extends EntityDto<string> {
  itemId?: string;
  itemName?: string;
  warehouseId?: string;
  typeOfTransaction?: string;
  bundleType?: string;
  voucherType?: string | null;
  voucherId?: string | null;
  postingDate?: string;
  totalQty?: number;
  totalAmount?: number;
  entryCount?: number;
  isCancelled?: boolean;
  entries?: BundleEntryDto[] | null;
}

export interface SerialAndBatchSummaryFilterDto {
  companyId?: string | null;
  voucherType?: string | null;
  voucherNo?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  serialNo?: string | null;
  batchId?: string | null;
  searchTerm?: string | null;
  includeCancelled?: boolean;
}

export interface SerialAndBatchSummaryReportDto {
  totalBundles?: number;
  totalEntries?: number;
  totalInwardQty?: number;
  totalOutwardQty?: number;
  totalStockValue?: number;
  rows?: SerialAndBatchSummaryRowDto[];
}

export interface SerialAndBatchSummaryRowDto {
  bundleId?: string;
  voucherType?: string;
  voucherId?: string;
  voucherNo?: string;
  postingDate?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  typeOfTransaction?: string;
  serialNo?: string | null;
  batchId?: string | null;
  batchNo?: string | null;
  quantity?: number;
  incomingRate?: number;
  stockValueDifference?: number;
  isCancelled?: boolean;
}

export interface SerialAndBatchWiseStockBalanceFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  includeZeroStockItems?: boolean;
  searchTerm?: string | null;
}

export interface SerialAndBatchWiseStockBalanceReportDto {
  totalItemsCount?: number;
  totalBatchesCount?: number;
  totalBalanceQty?: number;
  totalBalanceValue?: number;
  rows?: SerialAndBatchWiseStockBalanceRowDto[];
}

export interface SerialAndBatchWiseStockBalanceRowDto {
  rowId?: string;
  indent?: number;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  stockUom?: string;
  batchId?: string | null;
  batchNo?: string | null;
  serialNos?: string | null;
  openingQty?: number;
  openingValue?: number;
  inQty?: number;
  inValue?: number;
  outQty?: number;
  outValue?: number;
  balanceQty?: number;
  balanceValue?: number;
  valuationRate?: number;
}

export interface SerialNoAndBatchTraceabilityFilterDto {
  companyId?: string | null;
  itemId?: string | null;
  itemCode?: string | null;
  batchId?: string | null;
  batchNo?: string | null;
  serialNo?: string | null;
  traceabilityDirection?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  searchTerm?: string | null;
}

export interface SerialNoAndBatchTraceabilityNodeDto {
  nodeId?: string;
  direction?: string;
  indent?: number;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  serialNo?: string | null;
  batchId?: string | null;
  batchNo?: string | null;
  warehouseId?: string | null;
  warehouseName?: string | null;
  quantity?: number;
  referenceDocType?: string;
  referenceDocId?: string;
  referenceDocNo?: string;
  postingDateTime?: string;
  supplierId?: string | null;
  supplierName?: string | null;
  customerId?: string | null;
  customerName?: string | null;
  workOrderId?: string | null;
  workOrderNo?: string | null;
  batchExpiryDate?: string | null;
  warrantyExpiryDate?: string | null;
  amcExpiryDate?: string | null;
}

export interface SerialNoAndBatchTraceabilityReportDto {
  totalNodes?: number;
  rootNodesCount?: number;
  nodes?: SerialNoAndBatchTraceabilityNodeDto[];
}

export interface SerialNoDto extends EntityDto<string> {
  serialNumber?: string;
  itemId?: string;
  warehouseId?: string | null;
  companyId?: string;
  batchId?: string | null;
  customerId?: string | null;
  purchaseRate?: number;
  warrantyExpiryDate?: string | null;
  amcExpiryDate?: string | null;
  maintenanceStatus?: string;
  status?: number;
  creationTime?: string;
}

export interface SerialNoLedgerFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  serialNumber?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  voucherType?: string | null;
  searchTerm?: string | null;
}

export interface SerialNoLedgerReportDto {
  fromDate?: string | null;
  toDate?: string | null;
  rows?: SerialNoLedgerRowDto[];
  totalEntries?: number;
  inwardCount?: number;
  outwardCount?: number;
}

export interface SerialNoLedgerRowDto {
  postingDateTime?: string;
  serialNumber?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  qty?: number;
  valuationRate?: number;
  voucherType?: string;
  voucherId?: string | null;
  voucherNo?: string;
  status?: string;
  partyType?: string | null;
  partyName?: string | null;
}

export interface SerialNoWarrantyExpiryFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  customerId?: string | null;
  expiryType?: string | null;
  maintenanceStatus?: string | null;
  daysThreshold?: number | null;
  fromDate?: string | null;
  toDate?: string | null;
  searchTerm?: string | null;
}

export interface SerialNoWarrantyExpiryReportDto {
  asOfDate?: string;
  totalCount?: number;
  underWarrantyCount?: number;
  outOfWarrantyCount?: number;
  underAmcCount?: number;
  outOfAmcCount?: number;
  expiringSoonCount?: number;
  rows?: SerialNoWarrantyExpiryRowDto[];
}

export interface SerialNoWarrantyExpiryRowDto {
  serialNoId?: string;
  serialNumber?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  customerId?: string | null;
  customerName?: string | null;
  warehouseId?: string | null;
  warehouseName?: string | null;
  warrantyExpiryDate?: string | null;
  daysToWarrantyExpiry?: number | null;
  isWarrantyExpired?: boolean;
  amcExpiryDate?: string | null;
  daysToAmcExpiry?: number | null;
  isAmcExpired?: boolean;
  maintenanceStatus?: string;
  status?: SerialNoStatus;
  purchaseDocumentType?: string | null;
  deliveryDocumentType?: string | null;
}

export interface ShipmentParcelTemplateDto extends FullAuditedEntityDto<string> {
  parcelTemplateName?: string;
  length?: number;
  width?: number;
  height?: number;
  weight?: number;
  description?: string | null;
  isActive?: boolean;
}

export interface SplitBatchDto {
  sourceBatchId: string;
  newBatchNo: string;
  warehouseId: string;
  splitQuantity?: number;
  description?: string | null;
}

export interface SplitBatchResultDto {
  newBatchId?: string;
  newBatchNo?: string;
  stockEntryId?: string;
  stockEntryNumber?: string | null;
}

export interface StockAgeingBucketDefinitionDto {
  bucketIndex?: number;
  label?: string;
  minDays?: number;
  maxDays?: number | null;
}

export interface StockAgeingBucketValueDto {
  bucketIndex?: number;
  label?: string;
  qty?: number;
  stockValue?: number;
}

export interface StockAgeingFilterDto {
  companyId?: string;
  warehouseId?: string | null;
  itemGroupId?: string | null;
  itemId?: string | null;
  toDate?: string | null;
  ranges?: string | null;
  showWarehouseWiseStock?: boolean;
  includeZeroStock?: boolean;
  filterText?: string | null;
}

export interface StockAgeingReportDto {
  toDate?: string;
  buckets?: StockAgeingBucketDefinitionDto[];
  rows?: StockAgeingRowDto[];
  totalItems?: number;
  totalStockValue?: number;
  overallAverageAgeDays?: number;
  agedOver90Count?: number;
}

export interface StockAgeingRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  itemGroup?: string | null;
  brand?: string | null;
  warehouseId?: string | null;
  warehouseName?: string | null;
  totalQty?: number;
  valuationRate?: number;
  totalStockValue?: number;
  averageAgeDays?: number;
  oldestDays?: number;
  newestDays?: number;
  stockUom?: string;
  buckets?: StockAgeingBucketValueDto[];
}

export interface StockAnalyticsChartDto {
  labels?: string[];
  datapoints?: number[];
  unit?: string;
}

export interface StockAnalyticsPeriodColumnDto {
  key?: string;
  label?: string;
  startDate?: string;
  endDate?: string;
}

export interface StockAnalyticsReportDto {
  companyCurrency?: string;
  range?: string;
  valueOrQuantity?: string;
  periodColumns?: StockAnalyticsPeriodColumnDto[];
  rows?: StockAnalyticsRowDto[];
  totalRow?: StockAnalyticsRowDto;
  chart?: StockAnalyticsChartDto;
  totalItems?: number;
  totalClosingQuantity?: number;
  totalClosingValue?: number;
}

export interface StockAnalyticsRequestDto {
  companyId: string;
  fromDate?: string | null;
  toDate?: string | null;
  range?: string;
  valueOrQuantity?: string;
  warehouseId?: string | null;
  itemGroupId?: string | null;
  searchTerm?: string | null;
}

export interface StockAnalyticsRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  itemGroup?: string;
  brand?: string | null;
  uom?: string | null;
  openingBalance?: number;
  periodBalances?: Record<string, number>;
  closingBalance?: number;
}

export interface StockAvailabilityInsightDto {
  itemId?: string;
  itemName?: string | null;
  warehouseId?: string;
  warehouseName?: string | null;
  actualQty?: number;
  pickedQty?: number;
  reservedQty?: number;
  freeQty?: number;
  holdingPickLists?: HoldingPickListDto[];
}

export interface StockBalanceDto extends EntityDto<string> {
  itemId?: string;
  warehouseId?: string;
  itemName?: string | null;
  warehouseName?: string | null;
  actualQty?: number;
  orderedQty?: number;
  plannedQty?: number;
  reservedQty?: number;
  reservedQtyForProduction?: number;
  reservedQtyForSubContract?: number;
  reservedQtyForProductionPlan?: number;
  indentedQty?: number;
  projectedQty?: number;
  stockValue?: number;
  valuationRate?: number;
}

export interface StockBalanceReportDto {
  fromDate?: string;
  toDate?: string;
  rows?: StockBalanceReportRowDto[];
  totalOpeningQty?: number;
  totalInQty?: number;
  totalOutQty?: number;
  totalBalanceQty?: number;
  totalBalanceValue?: number;
}

export interface StockBalanceReportRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  batchId?: string | null;
  batchNo?: string | null;
  openingQty?: number;
  openingValue?: number;
  inQty?: number;
  inValue?: number;
  outQty?: number;
  outValue?: number;
  balanceQty?: number;
  balanceValue?: number;
  valuationRate?: number;
}

export interface StockClosingBalanceDto {
  id?: string;
  itemId?: string;
  itemName?: string | null;
  warehouseId?: string;
  warehouseName?: string | null;
  qty?: number;
  stockValue?: number;
  valuationRate?: number;
}

export interface StockClosingEntryDto extends EntityDto<string> {
  companyId?: string;
  toDate?: string;
  status?: number;
  totalEntries?: number;
  totalStockValue?: number;
  previousClosingEntryId?: string | null;
  scannedFromDate?: string | null;
  creationTime?: string;
  balances?: StockClosingBalanceDto[] | null;
}

export interface StockEntryDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  entryNumber?: string | null;
  entryType?: StockEntryType;
  postingDate?: string;
  referenceType?: string | null;
  referenceId?: string | null;
  workOrderId?: string | null;
  jobCardId?: string | null;
  fgCompletedQty?: number;
  processLossQty?: number;
  processLossPercentage?: number;
  isFgConversion?: boolean;
  weightPerPiece?: number;
  totalAdditionalCosts?: number;
  costCenterId?: string | null;
  projectId?: string | null;
  notes?: string | null;
  isOpening?: boolean;
  isReturn?: boolean;
  status?: string;
  items?: StockEntryItemDto[];
}

export interface StockEntryFgMappingDto {
  stockEntryId?: string;
  entryNumber?: string | null;
  entryType?: StockEntryType;
  status?: string;
  finishedGoods?: StockEntryFinishedGoodTargetDto[];
  rawMaterials?: RawMaterialMappingItemDto[];
}

export interface StockEntryFinishedGoodTargetDto {
  serialNo?: string | null;
  batchId?: string | null;
  batchNo?: string | null;
  itemId?: string;
  itemName?: string | null;
  targetType?: string;
}

export interface StockEntryItemDto {
  id?: string;
  itemId?: string;
  batchId?: string | null;
  itemName?: string | null;
  quantity?: number;
  sourceWarehouseId?: string | null;
  sourceWarehouseName?: string | null;
  targetWarehouseId?: string | null;
  targetWarehouseName?: string | null;
  valuationRate?: number | null;
  additionalCost?: number;
  isFinishedItem?: boolean;
  setBasicRateManually?: boolean;
  allowZeroValuationRate?: boolean;
  secondaryItemType?: string | null;
  valuationType?: SecondaryItemValuationType | null;
  bomSecondaryItemId?: string | null;
  costCenterId?: string | null;
  expenseAccountId?: string | null;
  projectId?: string | null;
  materialRequestItemId?: string | null;
  conversionFactor?: number;
  uom?: string | null;
  stockUom?: string;
  stockQty?: number;
  basicAmount?: number;
  amount?: number;
}

export interface StockGlComparisonDto {
  totalStockValue?: number;
  totalGlBalance?: number;
  difference?: number;
  isMatched?: boolean;
  warehouseCount?: number;
  itemCount?: number;
  asOfDate?: string;
  perWarehouse?: StockGlWarehouseComparisonDto[];
  mismatchedVouchers?: StockGlVoucherComparisonDto[];
}

export interface StockGlComparisonRequestDto {
  companyId?: string;
  asOfDate?: string | null;
}

export interface StockGlVoucherComparisonDto {
  ledgerType?: string;
  voucherType?: string;
  voucherId?: string;
  voucherNumber?: string | null;
  postingDate?: string;
  stockValue?: number;
  glBalance?: number;
  difference?: number;
}

export interface StockGlWarehouseComparisonDto {
  warehouseId?: string;
  warehouseName?: string;
  stockValue?: number;
  glBalance?: number;
  difference?: number;
  hasMismatch?: boolean;
  stockAccountId?: string | null;
  stockAccountName?: string | null;
}

export interface StockLedgerEntriesOfCancelledVouchersFilterDto {
  companyId?: string | null;
  voucherType?: string | null;
  itemId?: string | null;
  warehouseId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  searchTerm?: string | null;
}

export interface StockLedgerEntriesOfCancelledVouchersReportDto {
  totalUncancelledEntries?: number;
  distinctCancelledVouchersCount?: number;
  totalDiscrepancyQty?: number;
  totalDiscrepancyValue?: number;
  rows?: StockLedgerEntryOfCancelledVoucherRowDto[];
}

export interface StockLedgerEntryOfCancelledVoucherRowDto {
  sleId?: string;
  voucherType?: string;
  voucherId?: string;
  voucherNo?: string;
  postingDate?: string;
  postingTime?: string;
  postingDateTime?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  quantityChange?: number;
  stockValueDifference?: number;
  serialAndBatchBundleId?: string | null;
  serialAndBatchBundleName?: string | null;
  isBundleActive?: boolean;
}

export interface StockLedgerInvariantCheckFilterDto {
  itemId?: string;
  warehouseId?: string;
  showIncorrectEntries?: boolean;
}

export interface StockLedgerInvariantCheckReportDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  stockUom?: string | null;
  valuationMethod?: string;
  warehouseId?: string;
  warehouseName?: string;
  companyId?: string;
  totalEntries?: number;
  violationCount?: number;
  firstViolationIndex?: number | null;
  rows?: StockLedgerInvariantRowDto[];
}

export interface StockLedgerInvariantRowDto {
  sleId?: string;
  postingDateTime?: string;
  creationTime?: string;
  voucherType?: string | null;
  voucherId?: string | null;
  voucherNo?: string | null;
  batchId?: string | null;
  batchNo?: string | null;
  serialAndBatchBundleId?: string | null;
  useBatchwiseValuation?: boolean;
  quantityChange?: number;
  incomingRate?: number;
  consumptionRate?: number;
  qtyAfterTransaction?: number;
  expectedQtyAfterTransaction?: number;
  differenceInQty?: number;
  stockQueue?: string | null;
  fifoQueueQty?: number | null;
  fifoQtyDiff?: number | null;
  stockValue?: number;
  fifoStockValue?: number | null;
  fifoValueDiff?: number | null;
  stockValueDifference?: number;
  stockValueFromDiff?: number;
  diffValueDiff?: number;
  fifoStockDiff?: number | null;
  fifoDifferenceDiff?: number | null;
  valuationRate?: number;
  fifoValuationRate?: number | null;
  fifoValuationDiff?: number | null;
  balanceValueByQty?: number | null;
  valuationDiff?: number | null;
  isInvariantViolated?: boolean;
}

export interface StockLedgerReportDto {
  fromDate?: string;
  toDate?: string;
  rows?: StockLedgerRowDto[];
  totalIn?: number;
  totalOut?: number;
}

export interface StockLedgerRequestDto {
  companyId: string;
  fromDate: string;
  toDate: string;
  itemId?: string | null;
  warehouseId?: string | null;
}

export interface StockLedgerRowDto {
  postingDate?: string;
  itemName?: string;
  warehouseName?: string;
  quantityChange?: number;
  valuationRate?: number;
  stockValue?: number;
  balanceQuantity?: number;
  balanceValue?: number;
  voucherType?: string | null;
  voucherId?: string | null;
}

export interface StockLedgerVarianceFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  showOnlyViolations?: boolean;
}

export interface StockLedgerVarianceReportDto {
  totalViolations?: number;
  rows?: StockLedgerVarianceRowDto[];
}

export interface StockLedgerVarianceRowDto {
  sleId?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  valuationMethod?: string;
  postingDateTime?: string;
  creationTime?: string;
  voucherType?: string | null;
  voucherId?: string | null;
  voucherNo?: string | null;
  quantityChange?: number;
  qtyAfterTransaction?: number;
  expectedQtyAfterTransaction?: number;
  differenceInQty?: number;
  stockValue?: number;
  stockValueFromDiff?: number;
  diffValueDiff?: number;
  valuationRate?: number;
  balanceValueByQty?: number | null;
  valuationDiff?: number | null;
  hasViolation?: boolean;
}

export interface StockMovementItemDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  openingQty?: number;
  stockInQty?: number;
  stockOutQty?: number;
  closingQty?: number;
  stockInValue?: number;
  stockOutValue?: number;
  netMovement?: number;
}

export interface StockMovementSummaryDto {
  fromDate?: string;
  toDate?: string;
  totalItems?: number;
  totalStockIn?: number;
  totalStockOut?: number;
  totalStockInValue?: number;
  totalStockOutValue?: number;
  items?: StockMovementItemDto[];
}

export interface StockProjectedQtyFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  itemGroupId?: string | null;
  brand?: string | null;
  showOnlyShortage?: boolean;
  searchTerm?: string | null;
}

export interface StockProjectedQtyReportDto {
  rows?: StockProjectedQtyRowDto[];
  totalItems?: number;
  shortageCount?: number;
  totalActualQty?: number;
  totalProjectedQty?: number;
  totalShortageQty?: number;
}

export interface StockProjectedQtyRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  itemGroup?: string | null;
  brand?: string | null;
  uom?: string;
  warehouseId?: string;
  warehouseName?: string;
  actualQty?: number;
  plannedQty?: number;
  indentedQty?: number;
  orderedQty?: number;
  reservedQty?: number;
  reservedQtyForProduction?: number;
  reservedQtyForSubContract?: number;
  reservedQtyForProductionPlan?: number;
  totalReservedQty?: number;
  projectedQty?: number;
  reorderLevel?: number;
  reorderQty?: number;
  shortageQty?: number;
  hasShortage?: boolean;
}

export interface StockQtyVsBatchQtyReportDto {
  rows?: StockQtyVsBatchQtyRowDto[];
  totalRows?: number;
  totalMismatches?: number;
  totalBatchQty?: number;
  totalStockQty?: number;
  totalDifference?: number;
}

export interface StockQtyVsBatchQtyRequestDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  batchId?: string | null;
  showDisabledItems?: boolean;
  showOnlyDifferences?: boolean;
  searchTerm?: string | null;
}

export interface StockQtyVsBatchQtyRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  batchCount?: number;
  batchNumbers?: string;
  batchQty?: number;
  stockQty?: number;
  difference?: number;
  isMismatch?: boolean;
}

export interface StockQtyVsSerialNoCountFilterDto {
  companyId?: string | null;
  warehouseId?: string | null;
  itemId?: string | null;
  showDisabledItems?: boolean;
  showOnlyDifferences?: boolean;
  searchTerm?: string | null;
}

export interface StockQtyVsSerialNoCountReportDto {
  rows?: StockQtyVsSerialNoCountRowDto[];
  totalItems?: number;
  totalMismatches?: number;
  totalSerialCount?: number;
  totalStockQty?: number;
  totalDifference?: number;
}

export interface StockQtyVsSerialNoCountRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  serialNoCount?: number;
  stockQty?: number;
  difference?: number;
}

export interface StockReservationEntryDto extends EntityDto<string> {
  companyId?: string;
  itemId?: string;
  warehouseId?: string;
  voucherType?: string;
  voucherId?: string;
  voucherDetailId?: string | null;
  fromVoucherType?: string | null;
  fromVoucherId?: string | null;
  fromVoucherDetailId?: string | null;
  reservedQty?: number;
  deliveredQty?: number;
  transferredQty?: number;
  consumedQty?: number;
  availableQty?: number;
  batchId?: string | null;
  status?: number;
  creationTime?: string;
}

export interface StockValuationComparisonReportDto {
  companyId?: string;
  tolerance?: number;
  show?: string;
  totalEntriesEvaluated?: number;
  differenceCount?: number;
  rows?: StockValuationComparisonRowDto[];
}

export interface StockValuationComparisonRepostItemResultDto {
  itemId?: string;
  itemCode?: string;
  warehouseId?: string;
  warehouseName?: string;
  postingDate?: string;
  repostId?: string | null;
  reason?: string | null;
}

export interface StockValuationComparisonRepostPreviewRowDto {
  stockLedgerEntryId?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  postingDate?: string;
  postingTime?: string;
  isInClosedPeriod?: boolean;
  pendingRepostId?: string | null;
}

export interface StockValuationComparisonRepostRequestDto {
  companyId?: string;
  stockLedgerEntryIds?: string[];
}

export interface StockValuationComparisonRepostResultDto {
  created?: StockValuationComparisonRepostItemResultDto[];
  skipped?: StockValuationComparisonRepostItemResultDto[];
}

export interface StockValuationComparisonRequestDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  itemId?: string | null;
  itemGroupId?: string | null;
  warehouseId?: string | null;
  show?: string | null;
  tolerance?: number | null;
  showAdjustedDifferences?: boolean;
}

export interface StockValuationComparisonRowDto {
  stockLedgerEntryId?: string;
  postingDate?: string;
  postingTime?: string;
  postingDateTime?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string;
  warehouseName?: string;
  voucherType?: string;
  voucherId?: string | null;
  voucherNo?: string;
  serialAndBatchBundleId?: string | null;
  batchId?: string | null;
  batchNo?: string | null;
  actualQty?: number;
  qtyAfterTransaction?: number;
  expectedQtyAfterTransaction?: number;
  qtyDifference?: number;
  stockValueDifference?: number;
  expectedStockValueDifference?: number;
  stockValueDifferenceDifference?: number;
  valuationRate?: number;
  expectedValuationRate?: number;
  valuationRateDifference?: number;
  stockValue?: number;
  expectedStockValue?: number;
  stockValueDifferenceInBalance?: number;
  expectedBasis?: string;
  hasDifference?: boolean;
  adjustedBy?: string | null;
  pendingRepostId?: string | null;
}

export interface StockValuationRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  uom?: string;
  warehouseId?: string;
  warehouseName?: string;
  quantity?: number;
  valuationRate?: number;
  stockValue?: number;
}

export interface StockValuationSummaryDto {
  companyId?: string;
  totalStockValue?: number;
  totalItems?: number;
  totalWarehouses?: number;
  rows?: StockValuationRowDto[];
}

export interface SyncSerialNoStatusInputDto {
  companyId?: string;
  warehouseId?: string;
  itemId?: string | null;
}

export interface SyncSerialNoStatusResultDto {
  syncedCount?: number;
  message?: string;
}

export interface TotalStockSummaryFilterDto {
  companyId?: string | null;
  groupBy?: string;
  warehouseId?: string | null;
  itemGroupId?: string | null;
  searchTerm?: string | null;
}

export interface TotalStockSummaryReportDto {
  groupBy?: string;
  rows?: TotalStockSummaryRowDto[];
  totalItems?: number;
  totalQuantity?: number;
  totalStockValue?: number;
}

export interface TotalStockSummaryRowDto {
  groupName?: string;
  groupId?: string | null;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  itemGroup?: string | null;
  uom?: string | null;
  currentQty?: number;
  stockValue?: number;
  valuationRate?: number;
}

export interface TransitTransferItemDto {
  itemId?: string;
  quantity?: number;
  valuationRate?: number | null;
}

export interface UomCategoryDto extends FullAuditedEntityDto<string> {
  name?: string;
}

export interface UomDto extends EntityDto<string> {
  uomName?: string;
  mustBeWholeNumber?: boolean;
  category?: string | null;
  isEnabled?: boolean;
}

export interface UpdateQiTemplateDto extends CreateQiTemplateDto {
}

export interface VariantAttributeDto {
  attributeId?: string;
  value?: string;
}

export interface VoucherStockLedgerDto {
  voucherType?: string;
  voucherId?: string;
  entries?: VoucherStockLedgerEntryDto[];
  totalQtyIn?: number;
  totalQtyOut?: number;
  totalValueDifference?: number;
}

export interface VoucherStockLedgerEntryDto {
  postingDate?: string;
  itemCode?: string | null;
  itemName?: string | null;
  warehouseName?: string;
  quantityChange?: number;
  valuationRate?: number;
  stockValueDifference?: number;
  balanceQuantity?: number;
  balanceValue?: number;
}

export interface WarehouseAccountDto extends EntityDto<string> {
  warehouseId?: string;
  warehouseName?: string | null;
  companyId?: string;
  accountId?: string;
  accountName?: string | null;
  stockReceivedButNotBilledAccountId?: string | null;
  stockDeliveredButNotBilledAccountId?: string | null;
  stockAdjustmentAccountId?: string | null;
}

export interface WarehouseColumnDto {
  warehouseId?: string;
  warehouseName?: string;
}

export interface WarehouseDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  branchId?: string | null;
  name?: string;
  warehouseCode?: string | null;
  address?: string | null;
  city?: string | null;
  state?: string | null;
  postalCode?: string | null;
  country?: string | null;
  parentWarehouseId?: string | null;
  isGroup?: boolean;
  isActive?: boolean;
  warehouseType?: WarehouseType;
  defaultAccountId?: string | null;
}

export interface WarehouseStockBalanceItemDto {
  warehouseId?: string;
  warehouseName?: string;
  warehouseCode?: string | null;
  parentWarehouseId?: string | null;
  parentWarehouseName?: string | null;
  isGroup?: boolean;
  isActive?: boolean;
  indent?: number;
  stockBalance?: number;
  directStockBalance?: number;
  totalQuantity?: number;
  directQuantity?: number;
  itemCount?: number;
}

export interface WarehouseWiseItemBalanceAgeAndValueFilterDto {
  companyId?: string;
  warehouseId?: string | null;
  itemId?: string | null;
  itemGroupId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
  filterTotalZeroQty?: boolean;
  searchTerm?: string | null;
}

export interface WarehouseWiseItemBalanceAgeAndValueReportDto {
  companyId?: string;
  asOfDate?: string;
  warehouseColumns?: WarehouseColumnDto[];
  rows?: WarehouseWiseItemBalanceAgeAndValueRowDto[];
  totalItems?: number;
  totalQuantity?: number;
  totalStockValue?: number;
  averageAgeDays?: number;
}

export interface WarehouseWiseItemBalanceAgeAndValueRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  itemGroup?: string | null;
  brand?: string | null;
  stockUom?: string | null;
  totalStockValue?: number;
  averageAgeDays?: number;
  totalQty?: number;
  warehouseBalances?: Record<string, number>;
}

export interface WarehouseWiseStockBalanceFilterDto {
  companyId: string;
  warehouseId?: string | null;
  showDisabledWarehouses?: boolean;
  asOfDate?: string | null;
}

export interface WarehouseWiseStockBalanceReportDto {
  companyId?: string;
  companyName?: string;
  asOfDate?: string | null;
  totalStockBalance?: number;
  totalQuantity?: number;
  totalWarehouseCount?: number;
  activeWarehouseCount?: number;
  items?: WarehouseStockBalanceItemDto[];
}

export interface UomConversionDto extends EntityDto<string> {
  fromUom?: string;
  toUom?: string;
  conversionFactor?: number;
  itemId?: string | null;
}
