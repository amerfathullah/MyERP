import type { AuditedEntityDto, EntityDto, FullAuditedEntityDto, PagedAndSortedResultRequestDto } from '@abp/ng.core';
import type { SecondaryItemType } from './secondary-item-type.enum';
import type { SalesForecastFrequency } from './sales-forecast-frequency.enum';
import type { JobCardStatus } from './job-card-status.enum';
import type { ProductionPlanStatus } from './production-plan-status.enum';
import type { MrpBucketSize } from './mrp-bucket-size.enum';
import type { SubAssemblyType } from './sub-assembly-type.enum';
import type { WorkOrderStatus } from './work-order-status.enum';
import type { SecondaryItemValuationType } from './secondary-item-valuation-type.enum';

export interface AddTimeLogDto {
  fromTime?: string;
  toTime?: string;
  completedQty?: number;
  processLossQty?: number | null;
  pendingQty?: number | null;
}

export interface BomCreatorDto extends EntityDto<string> {
  companyId?: string;
  finishedGoodItemId?: string;
  qty?: number;
  uom?: string | null;
  isPhantom?: boolean;
  routingId?: string | null;
  defaultWarehouseId?: string | null;
  rmCostAsPer?: string;
  rawMaterialCost?: number;
  remarks?: string | null;
  status?: number;
  errorLog?: string | null;
  items?: BomCreatorItemDto[];
}

export interface BomCreatorItemDto {
  itemId?: string;
  itemName?: string;
  fgItemId?: string;
  isExpandable?: boolean;
  qty?: number;
  rate?: number;
  amount?: number;
  uom?: string | null;
  conversionFactor?: number;
  stockUom?: string;
  operationId?: string | null;
  isSubcontracted?: boolean;
  isPhantomItem?: boolean;
  sourcedBySupplier?: boolean;
  instruction?: string | null;
  bomCreated?: boolean;
}

export interface BomExplorerDto {
  bomId?: string;
  bomNumber?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  baseQuantity?: number;
  explodedQuantity?: number;
  uom?: string | null;
  rows?: BomExplorerRowDto[];
  totalComponents?: number;
  totalSubBoms?: number;
  totalCost?: number;
}

export interface BomExplorerRequestDto {
  companyId?: string;
  bomId?: string;
  quantity?: number;
  warehouseId?: string | null;
}

export interface BomExplorerRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  bomLevel?: number;
  indent?: number;
  subBomId?: string | null;
  subBomNumber?: string | null;
  qty?: number;
  uom?: string | null;
  stockQty?: number;
  stockUom?: string | null;
  rate?: number;
  amount?: number;
  isPhantom?: boolean;
  doNotExplode?: boolean;
  description?: string | null;
  availableQty?: number;
  hasSufficientStock?: boolean;
}

export interface BomLookupDto {
  id?: string;
  bomNumber?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  quantity?: number;
  uom?: string | null;
  isDefault?: boolean;
}

export interface BomMaterialAvailabilityDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  requiredQtyPerUnit?: number;
  requiredQtyForBatch?: number;
  availableQty?: number;
  shortage?: number;
  isSufficient?: boolean;
}

export interface BomOperationsTimeReportDto {
  rows?: BomOperationsTimeRowDto[];
  totalBoms?: number;
  totalOperations?: number;
  totalTimeInMinutes?: number;
}

export interface BomOperationsTimeRequestDto {
  companyId?: string;
  itemId?: string | null;
  bomId?: string | null;
  workstationId?: string | null;
}

export interface BomOperationsTimeRowDto {
  bomId?: string;
  bomNumber?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  uom?: string;
  operationId?: string;
  operationName?: string;
  workstationId?: string | null;
  workstationName?: string | null;
  timeInMins?: number;
  usedAsSubassemblyItems?: number;
}

export interface BomSearchFilterDto {
  companyId?: string | null;
  item1Id?: string | null;
  item2Id?: string | null;
  item3Id?: string | null;
  item4Id?: string | null;
  item5Id?: string | null;
  itemIds?: string[] | null;
  searchSubAssemblies?: boolean;
  searchTerm?: string | null;
}

export interface BomSearchReportDto {
  totalMatches?: number;
  bomMatchesCount?: number;
  productBundleMatchesCount?: number;
  rows?: BomSearchRowDto[];
}

export interface BomSearchRowDto {
  parentId?: string;
  parentName?: string;
  docType?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  quantity?: number;
  uom?: string | null;
  companyId?: string | null;
  companyName?: string | null;
  isActive?: boolean;
  isDefault?: boolean;
  totalCost?: number | null;
  foundInSubAssembly?: boolean;
  componentItemsSummary?: string;
}

export interface BomStockAnalysisDto {
  bomId?: string;
  bomNumber?: string;
  itemName?: string;
  bomQuantity?: number;
  requestedQty?: number;
  canManufactureQty?: number;
  allMaterialsSufficient?: boolean;
  materials?: BomMaterialAvailabilityDto[];
}

export interface BomVarianceReportDto {
  companyId?: string;
  rows?: BomVarianceReportRowDto[];
  totalWorkOrders?: number;
  totalOrderedQty?: number;
  totalProducedQty?: number;
  totalRequiredQty?: number;
  totalConsumedQty?: number;
  totalVarianceQty?: number;
}

export interface BomVarianceReportRequestDto {
  companyId?: string;
  bomId?: string | null;
  workOrderId?: string | null;
  onlyOverproduced?: boolean;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface BomVarianceReportRowDto {
  workOrderId?: string;
  workOrderNumber?: string;
  bomId?: string;
  bomNumber?: string;
  finishedGoodItemId?: string;
  finishedGoodItemCode?: string;
  finishedGoodItemName?: string;
  orderedQty?: number;
  producedQty?: number;
  rawMaterialItemId?: string;
  rawMaterialItemCode?: string;
  rawMaterialItemName?: string;
  requiredQty?: number;
  consumedQty?: number;
  varianceQty?: number;
}

export interface CostOfPoorQualityReportDto {
  companyId?: string;
  rows?: CostOfPoorQualityReportRowDto[];
  totalJobCards?: number;
  totalTimeInMins?: number;
  totalOperatingCost?: number;
}

export interface CostOfPoorQualityReportRequestDto {
  companyId?: string;
  workOrderId?: string | null;
  operationId?: string | null;
  workstationId?: string | null;
  productionItemId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface CostOfPoorQualityReportRowDto {
  jobCardId?: string;
  workOrderId?: string;
  workOrderNumber?: string;
  productionItemId?: string;
  productionItemCode?: string;
  productionItemName?: string;
  operationId?: string;
  operationName?: string;
  workstationId?: string | null;
  workstationName?: string | null;
  hourRate?: number;
  totalTimeInMins?: number;
  operatingCost?: number;
  startedAt?: string | null;
  completedAt?: string | null;
}

export interface CreateJobCardDto {
  companyId?: string;
  workOrderId?: string;
  operationId?: string;
  workstationId?: string | null;
  batchSplit?: boolean;
  weightPerPiece?: number | null;
  forQuantity?: number;
  sequenceId?: number;
  plannedTimeInMins?: number;
  isCorrective?: boolean;
  hourRate?: number | null;
  forJobCardId?: string | null;
  amendedFromId?: string | null;
  secondaryItems?: CreateJobCardSecondaryItemDto[];
}

export interface CreateJobCardSecondaryItemDto {
  itemId?: string;
  itemName?: string;
  description?: string | null;
  stockQty?: number;
  stockUom?: string;
  secondaryItemType?: SecondaryItemType;
  bomSecondaryItemId?: string | null;
  idx?: number | null;
}

export interface CreateMasterProductionScheduleDto {
  companyId?: string;
  postingDate?: string;
  fromDate?: string;
  parentWarehouseId?: string | null;
  salesForecastId?: string | null;
}

export interface CreateOrdersFromMrpInput {
  companyId?: string;
  warehouseId?: string | null;
  mpsId?: string | null;
  selectedRows?: MrpOrderRowInputDto[];
}

export interface CreateProductionPlanDto {
  companyId: string;
  postingDate?: string;
  combineItems?: boolean;
  ignoreExistingOrderedQty?: boolean;
  considerMinimumOrderQty?: boolean;
  includeSafetyStock?: boolean;
  skipAvailableSubAssemblyItem?: boolean;
  rawMaterialGroupWarehouseId?: string | null;
  forWarehouseId?: string | null;
  subAssemblyWarehouseId?: string | null;
  reserveStock?: boolean;
  notes?: string | null;
  items?: CreateProductionPlanItemDto[];
}

export interface CreateProductionPlanFromMpsInput {
  forWarehouseId?: string | null;
  combineItems?: boolean;
}

export interface CreateProductionPlanItemDto {
  itemId: string;
  itemName: string;
  bomId: string;
  plannedQty?: number;
  warehouseId?: string | null;
  plannedStartDate?: string | null;
  salesOrderId?: string | null;
  salesOrderItemId?: string | null;
  isProductBundleItem?: boolean;
  materialRequestId?: string | null;
}

export interface CreateSalesForecastDto {
  companyId?: string;
  fromDate?: string;
  parentWarehouseId?: string;
  frequency?: SalesForecastFrequency;
  demandNumber?: number;
  selectedItemIds?: string[];
}

export interface CreateUpdateBomCreatorDto {
  companyId?: string;
  finishedGoodItemId?: string;
  qty?: number;
  uom?: string | null;
  isPhantom?: boolean;
  routingId?: string | null;
  defaultWarehouseId?: string | null;
  rmCostAsPer?: string;
  remarks?: string | null;
  items?: BomCreatorItemDto[];
}

export interface CreateUpdateDowntimeEntryDto {
  companyId?: string;
  workstationId?: string;
  operatorId?: string;
  fromTime?: string;
  toTime?: string;
  stopReason?: string;
  remarks?: string | null;
}

export interface CreateUpdatePlantFloorDto {
  companyId: string;
  floorName: string;
  warehouseId?: string | null;
  description?: string | null;
  isActive?: boolean;
}

export interface CreateWorkstationTypeCostDto {
  component?: string;
  operatingCost?: number;
}

export interface CreateWorkstationTypeDto {
  name?: string;
  description?: string | null;
  costs?: CreateWorkstationTypeCostDto[];
}

export interface DailyProductionPointDto {
  date?: string;
  producedQty?: number;
}

export interface DowntimeAnalysisReportDto {
  rows?: DowntimeAnalysisRowDto[];
  totalEntries?: number;
  totalDowntimeHours?: number;
  totalDowntimeMinutes?: number;
  workstationSummaries?: DowntimeSummaryItemDto[];
  reasonSummaries?: DowntimeSummaryItemDto[];
}

export interface DowntimeAnalysisRequestDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  workstationId?: string | null;
  operatorId?: string | null;
}

export interface DowntimeAnalysisRowDto {
  id?: string;
  workstationId?: string;
  workstationName?: string;
  operatorId?: string;
  operatorName?: string;
  fromTime?: string;
  toTime?: string;
  downtimeMinutes?: number;
  downtimeHours?: number;
  stopReason?: string;
  remarks?: string | null;
}

export interface DowntimeEntryDto extends EntityDto<string> {
  companyId?: string;
  workstationId?: string;
  operatorId?: string;
  fromTime?: string;
  toTime?: string;
  downtimeMinutes?: number;
  stopReason?: string;
  remarks?: string | null;
}

export interface DowntimeSummaryItemDto {
  label?: string;
  hours?: number;
  count?: number;
}

export interface ExponentialSmoothingForecastingDto {
  periods?: ForecastingPeriodDto[];
  totalDemandPastData?: number;
  totalForecastPastData?: number;
  totalForecastFutureData?: number;
  rows?: ExponentialSmoothingForecastingRowDto[];
  totalRow?: ExponentialSmoothingForecastingRowDto | null;
}

export interface ExponentialSmoothingForecastingFilterDto {
  companyId?: string | null;
  basedOnDocument?: string;
  basedOnField?: string;
  periodicity?: string;
  fromDate?: string;
  toDate?: string;
  noOfYears?: number;
  smoothingConstant?: number;
  itemId?: string | null;
  warehouseId?: string | null;
  searchTerm?: string | null;
}

export interface ExponentialSmoothingForecastingRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  warehouseId?: string | null;
  warehouseName?: string;
  averageHistoricalDemand?: number;
  periodValues?: Record<string, number>;
  totalDemand?: number;
  totalForecast?: number;
}

export interface FetchMaterialRequestsDto {
  fromDate?: string | null;
  toDate?: string | null;
}

export interface FetchSalesOrdersDto {
  customerId?: string | null;
  itemId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface ForecastingPeriodDto {
  key?: string;
  label?: string;
  fromDate?: string;
  toDate?: string;
  isForecast?: boolean;
}

export interface GetJobCardListDto extends PagedAndSortedResultRequestDto {
  workOrderId?: string | null;
  companyId?: string | null;
  status?: JobCardStatus | null;
  filter?: string | null;
}

export interface GetPlantFloorListDto extends PagedAndSortedResultRequestDto {
  companyId?: string | null;
  filter?: string | null;
}

export interface GetProductionPlanListDto extends PagedAndSortedResultRequestDto {
  status?: ProductionPlanStatus | null;
  companyId?: string | null;
  filter?: string | null;
}

export interface IssuedItemsAgainstWorkOrderReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  rows?: IssuedItemsAgainstWorkOrderRowDto[];
  totalWorkOrders?: number;
  totalIssuedLines?: number;
  totalQuantity?: number;
  totalAmount?: number;
}

export interface IssuedItemsAgainstWorkOrderRequestDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  workOrderId?: string | null;
  itemId?: string | null;
  sourceWarehouseId?: string | null;
}

export interface IssuedItemsAgainstWorkOrderRowDto {
  workOrderId?: string;
  workOrderNumber?: string;
  issueDate?: string;
  stockEntryId?: string;
  stockEntryNumber?: string;
  finishedGoodItemId?: string;
  finishedGoodCode?: string;
  finishedGoodName?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  quantity?: number;
  uom?: string;
  amount?: number;
  sourceWarehouseId?: string | null;
  sourceWarehouseName?: string | null;
  targetWarehouseId?: string | null;
  targetWarehouseName?: string | null;
  projectedQtyAtSource?: number;
  actualQtyAtSource?: number;
}

export interface JobCardChartDatasetDto {
  name?: string;
  values?: number[];
}

export interface JobCardCompletionDefaultsDto {
  jobCardId?: string;
  forQuantity?: number;
  pendingQty?: number;
  maxCompletableQty?: number | null;
  defaultCompletedQty?: number;
  defaultPendingQty?: number;
}

export interface JobCardDto extends EntityDto<string> {
  companyId?: string;
  workOrderId?: string;
  operationId?: string;
  bomOperationId?: string | null;
  workstationId?: string | null;
  productionItemId?: string | null;
  finishedGoodItemId?: string | null;
  semiFgBomId?: string | null;
  isCorrective?: boolean;
  batchSplit?: boolean;
  weightPerPiece?: number | null;
  forQuantity?: number;
  completedQty?: number;
  transferredQty?: number;
  requestedQty?: number;
  pendingQty?: number;
  processLossQty?: number;
  totalTimeInMins?: number;
  plannedTimeInMins?: number;
  hourRate?: number;
  maxCompletableQty?: number | null;
  sequenceId?: number;
  status?: number;
  startedAt?: string | null;
  completedAt?: string | null;
  timeLogs?: JobCardTimeLogDto[];
  secondaryItems?: JobCardSecondaryItemDto[];
  creationTime?: string;
}

export interface JobCardRawMaterialDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string;
  uom?: string;
  sourceWarehouseId?: string | null;
  sourceWarehouseName?: string | null;
  wipWarehouseId?: string | null;
  requiredQty?: number;
  transferredQty?: number;
  pendingQty?: number;
  stockQty?: number;
  isAvailable?: boolean;
}

export interface JobCardSecondaryItemDto extends EntityDto<string> {
  jobCardId?: string;
  itemId?: string;
  itemName?: string;
  description?: string | null;
  stockQty?: number;
  stockUom?: string;
  secondaryItemType?: SecondaryItemType;
  bomSecondaryItemId?: string | null;
  idx?: number;
}

export interface JobCardSummaryChartDto {
  labels?: string[];
  datasets?: JobCardChartDatasetDto[];
}

export interface JobCardSummaryDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  rows?: JobCardSummaryRowDto[];
  chart?: JobCardSummaryChartDto;
  totalJobCards?: number;
  totalCompletedQty?: number;
  totalTimeInMins?: number;
}

export interface JobCardSummaryRequestDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  workOrderIds?: string[] | null;
  productionItemIds?: string[] | null;
  workstationId?: string | null;
  operationId?: string | null;
  status?: JobCardStatus | null;
}

export interface JobCardSummaryRowDto {
  id?: string;
  postingDate?: string;
  status?: string;
  statusCode?: JobCardStatus;
  workOrderId?: string;
  workOrderNumber?: string;
  productionItemId?: string;
  productionItemCode?: string;
  productionItemName?: string;
  workstationId?: string | null;
  workstationName?: string | null;
  operationId?: string | null;
  operationName?: string | null;
  totalCompletedQty?: number;
  fromTime?: string | null;
  toTime?: string | null;
  totalTimeInMins?: number;
}

export interface JobCardTimeLogDto {
  id?: string;
  fromTime?: string;
  toTime?: string;
  timeInMins?: number;
  completedQty?: number;
}

export interface ManufacturingSettingsDto extends EntityDto<string> {
  companyId?: string;
  overproductionPercentage?: number;
  backflushRawMaterialsBasedOn?: string;
  materialConsumption?: boolean;
  transferExtraMaterialsPercentage?: number;
  minsBetweenOperations?: number;
  capacityPlanningForDays?: number;
  makeSerialNoBatchFromWorkOrder?: boolean;
  updateBomCostsAutomatically?: boolean;
  allowOvertime?: boolean;
  allowProductionOnHolidays?: boolean;
  disableCapacityPlanning?: boolean;
  jobCardExcessTransfer?: boolean;
  enforceTimeLogs?: boolean;
  addCorrectiveOpCostInFGValuation?: boolean;
  validateComponentsQuantitiesPerBom?: boolean;
  allowAlternativeFinishedGoods?: boolean;
  overproductionPercentageForSalesOrder?: number;
}

export interface MasterProductionScheduleDto extends EntityDto<string> {
  companyId?: string;
  scheduleNumber?: string;
  status?: number;
  postingDate?: string;
  fromDate?: string;
  toDate?: string | null;
  parentWarehouseId?: string | null;
  salesForecastId?: string | null;
  salesOrders?: MpsSalesOrderRefDto[];
  materialRequests?: MpsMaterialRequestRefDto[];
  items?: MasterProductionScheduleItemDto[];
}

export interface MasterProductionScheduleItemDto {
  id?: string;
  itemId?: string;
  itemName?: string;
  bomId?: string | null;
  uom?: string;
  warehouseId?: string | null;
  deliveryDate?: string;
  plannedQty?: number;
  cumulativeLeadTimeDays?: number;
  orderReleaseDate?: string;
}

export interface MasterProductionScheduleSummaryDto {
  id?: string;
  scheduleNumber?: string;
  status?: number;
  totalItemsCount?: number;
  totalPlannedQty?: number;
  earliestReleaseDate?: string | null;
  latestDeliveryDate?: string | null;
  salesOrdersCount?: number;
  materialRequestsCount?: number;
}

export interface MaterialRequirementsPlanningFilterDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  bucketSize?: MrpBucketSize;
  itemId?: string | null;
  warehouseId?: string | null;
  includeSafetyStock?: boolean;
}

export interface MaterialRequirementsPlanningReportDto {
  buckets?: MrpPeriodBucketDto[];
  rows?: MrpItemRowDto[];
  requirements?: MrpPlannedOrderRequirementDto[];
}

export interface MpsMaterialRequestRefDto {
  materialRequestId?: string;
  materialRequestDate?: string;
}

export interface MpsSalesOrderRefDto {
  salesOrderId?: string;
  salesOrderDate?: string;
  customerId?: string;
  grandTotal?: number;
  status?: string | null;
}

export interface MrpItemBucketDataDto {
  bucketFromDate?: string;
  grossRequirements?: number;
  scheduledReceipts?: number;
  projectedAvailableBalance?: number;
  plannedOrders?: number;
}

export interface MrpItemRowDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  uom?: string;
  isRawMaterial?: boolean;
  safetyStock?: number;
  currentStock?: number;
  buckets?: MrpItemBucketDataDto[];
}

export interface MrpOrderRowInputDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string | null;
  typeOfMaterial?: string;
  bomId?: string | null;
  uom?: string | null;
  quantity?: number;
  deliveryDate?: string;
  releaseDate?: string | null;
  defaultSupplierId?: string | null;
  warehouseId?: string | null;
  rowId?: string | null;
  parentRowId?: string | null;
}

export interface MrpOrdersCreatedDto {
  purchaseOrderIds?: string[];
  workOrderIds?: string[];
  purchaseOrdersCount?: number;
  workOrdersCount?: number;
  message?: string;
}

export interface MrpPeriodBucketDto {
  fromDate?: string;
  toDate?: string;
  label?: string;
}

export interface MrpPlannedOrderRequirementDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  uom?: string;
  typeOfMaterial?: string;
  bomId?: string | null;
  bomNo?: string | null;
  requiredQty?: number;
  plannedQty?: number;
  projectedQty?: number;
  minOrderQty?: number;
  safetyStock?: number;
  leadTimeDays?: number;
  deliveryDate?: string;
  releaseDate?: string;
  defaultSupplierId?: string | null;
  defaultSupplierName?: string | null;
  warehouseId?: string | null;
  rowId?: string | null;
  parentRowId?: string | null;
}

export interface OpenSalesOrderItemDto {
  salesOrderId?: string;
  salesOrderItemId?: string;
  salesOrderNumber?: string;
  customerId?: string;
  customerName?: string | null;
  transactionDate?: string;
  deliveryDate?: string | null;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  description?: string | null;
  stockUom?: string;
  stockQty?: number;
  orderedQty?: number;
  alreadyPlannedQty?: number;
  unplannedQty?: number;
  warehouseId?: string | null;
  bomId?: string | null;
}

export interface PlantFloorDto extends FullAuditedEntityDto<string> {
  companyId?: string;
  companyName?: string | null;
  floorName?: string;
  warehouseId?: string | null;
  warehouseName?: string | null;
  description?: string | null;
  isActive?: boolean;
}

export interface PooledBinDetailsDto {
  actualQty?: number;
  projectedQty?: number;
}

export interface ProcessLossReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  rows?: ProcessLossReportRowDto[];
  totalProducedQty?: number;
  totalProcessLossQty?: number;
  totalProcessLossValue?: number;
  totalFgValue?: number;
  totalRmValue?: number;
}

export interface ProcessLossReportRequestDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  itemId?: string | null;
  workOrderId?: string | null;
}

export interface ProcessLossReportRowDto {
  workOrderId?: string;
  workOrderNumber?: string;
  productionItemId?: string;
  itemCode?: string;
  itemName?: string;
  status?: string;
  qtyToManufacture?: number;
  producedQty?: number;
  outputQty?: number;
  processLossQty?: number;
  totalProcessLossValue?: number;
  totalFgValue?: number;
  totalRmValue?: number;
}

export interface ProductionAnalyticsDto {
  totalWorkOrders?: number;
  completedCount?: number;
  inProcessCount?: number;
  overdueCount?: number;
  completionRate?: number;
  totalPlannedQty?: number;
  totalProducedQty?: number;
  productionEfficiency?: number;
  statusBreakdown?: ProductionStatusCountDto[];
  dailyTrend?: DailyProductionPointDto[];
  topProducedItems?: TopProducedItemDto[];
}

export interface ProductionPlanDto extends AuditedEntityDto<string> {
  planNumber?: string;
  status?: ProductionPlanStatus;
  companyId?: string;
  postingDate?: string;
  combineItems?: boolean;
  ignoreExistingOrderedQty?: boolean;
  considerMinimumOrderQty?: boolean;
  includeSafetyStock?: boolean;
  skipAvailableSubAssemblyItem?: boolean;
  rawMaterialGroupWarehouseId?: string | null;
  forWarehouseId?: string | null;
  subAssemblyWarehouseId?: string | null;
  reserveStock?: boolean;
  notes?: string | null;
  plannedItems?: ProductionPlanItemDto[];
  materialRequirements?: ProductionPlanMrItemDto[];
}

export interface ProductionPlanItemDto {
  id?: string;
  itemId?: string;
  itemName?: string;
  bomId?: string;
  plannedQty?: number;
  orderedQty?: number;
  pendingQty?: number;
  producedQty?: number;
  warehouseId?: string | null;
  plannedStartDate?: string | null;
  salesOrderId?: string | null;
  salesOrderItemId?: string | null;
  isProductBundleItem?: boolean;
  materialRequestId?: string | null;
  workOrderId?: string | null;
}

export interface ProductionPlanMaterialDownloadRowDto {
  itemCode?: string;
  itemName?: string;
  description?: string;
  stockUom?: string;
  warehouse?: string;
  requiredBomQty?: number;
  projectedQty?: number;
  actualQty?: number;
  orderedQty?: number;
  plannedQty?: number;
  reservedQtyForProduction?: number;
  safetyStock?: number;
  requiredQty?: number;
  uom?: string;
}

export interface ProductionPlanMrItemDto {
  id?: string;
  itemId?: string;
  itemName?: string;
  requiredQty?: number;
  orderedQty?: number;
  availableQty?: number;
  plannedQty?: number;
  minOrderQty?: number;
  safetyStock?: number;
  uom?: string | null;
  warehouseId?: string | null;
  materialRequestId?: string | null;
  procurementType?: SubAssemblyType;
}

export interface ProductionPlanSummaryDto {
  productionPlanId?: string;
  planNumber?: string;
  rows?: ProductionPlanSummaryRowDto[];
}

export interface ProductionPlanSummaryRowDto {
  indent?: number;
  itemCode?: string;
  itemName?: string;
  salesOrderNumber?: string | null;
  documentType?: string | null;
  documentName?: string | null;
  status?: string | null;
  bomLevel?: number;
  qty?: number;
  producedQty?: number;
  pendingQty?: number;
}

export interface ProductionPlanVisualizerDto {
  planId?: string;
  planNumber?: string;
  status?: ProductionPlanStatus;
  totalPlannedQty?: number;
  totalProducedQty?: number;
  completionPercentage?: number;
  finishedGoods?: VisualizerFinishedGoodDto[];
  rawMaterials?: VisualizerMaterialDto[];
}

export interface ProductionPlanningReportDto {
  totalOrdersCount?: number;
  totalRawMaterialsCount?: number;
  totalRequiredQty?: number;
  totalAllottedQty?: number;
  totalShortageQty?: number;
  totalExpectedArrivalQty?: number;
  rows?: ProductionPlanningReportRowDto[];
}

export interface ProductionPlanningReportFilterDto {
  companyId?: string | null;
  basedOn?: string;
  rawMaterialWarehouseId?: string | null;
  itemId?: string | null;
  searchTerm?: string | null;
}

export interface ProductionPlanningReportRowDto {
  rowId?: string;
  orderNo?: string;
  orderType?: string;
  productionItemCode?: string;
  productionItemName?: string;
  forWarehouse?: string;
  qtyToManufacture?: number;
  availableProductionQty?: number;
  plannedDate?: string | null;
  rawMaterialCode?: string;
  rawMaterialName?: string;
  rawMaterialWarehouse?: string;
  requiredQty?: number;
  allottedQty?: number;
  shortageQty?: number;
  expectedArrivalDate?: string | null;
  expectedArrivalQty?: number;
}

export interface ProductionStatusCountDto {
  status?: string;
  count?: number;
  color?: string;
}

export interface SalesForecastDto extends EntityDto<string> {
  companyId?: string;
  forecastNumber?: string;
  status?: number;
  forecastStatus?: string;
  postingDate?: string;
  fromDate?: string;
  frequency?: string;
  demandNumber?: number;
  parentWarehouseId?: string;
  selectedItemIds?: string[];
  items?: SalesForecastItemDto[];
}

export interface SalesForecastItemDto {
  id?: string;
  itemId?: string;
  itemName?: string;
  uom?: string;
  warehouseId?: string | null;
  deliveryDate?: string;
  demandQty?: number;
}

export interface SaveManufacturingSettingsDto {
  companyId?: string;
  overproductionPercentage?: number;
  overproductionPercentageForSalesOrder?: number;
  backflushRawMaterialsBasedOn?: string;
  materialConsumption?: boolean;
  transferExtraMaterialsPercentage?: number;
  minsBetweenOperations?: number;
  capacityPlanningForDays?: number;
  makeSerialNoBatchFromWorkOrder?: boolean;
  updateBomCostsAutomatically?: boolean;
  allowOvertime?: boolean;
  allowProductionOnHolidays?: boolean;
  disableCapacityPlanning?: boolean;
  jobCardExcessTransfer?: boolean;
  enforceTimeLogs?: boolean;
  addCorrectiveOpCostInFGValuation?: boolean;
  validateComponentsQuantitiesPerBom?: boolean;
  allowAlternativeFinishedGoods?: boolean;
}

export interface TopProducedItemDto {
  itemId?: string;
  itemName?: string;
  totalProduced?: number;
  workOrderCount?: number;
}

export interface UpdateMasterProductionScheduleDto {
  postingDate?: string;
  fromDate?: string;
  parentWarehouseId?: string | null;
  salesForecastId?: string | null;
  items?: MasterProductionScheduleItemDto[];
}

export interface UpdateSalesForecastDto {
  fromDate?: string;
  parentWarehouseId?: string;
  frequency?: SalesForecastFrequency;
  demandNumber?: number;
  selectedItemIds?: string[];
  items?: SalesForecastItemDto[] | null;
}

export interface VisualizerFinishedGoodDto {
  itemId?: string;
  itemName?: string;
  plannedQty?: number;
  producedQty?: number;
  pendingQty?: number;
  warehouseId?: string | null;
  plannedStartDate?: string | null;
  salesOrderId?: string | null;
  workOrders?: VisualizerLinkedDocDto[];
}

export interface VisualizerLinkedDocDto {
  id?: string;
  documentNumber?: string;
  status?: string;
  qty?: number;
  completedQty?: number;
}

export interface VisualizerMaterialDto {
  itemId?: string;
  itemName?: string;
  requiredQty?: number;
  availableQty?: number;
  orderedQty?: number;
  receivedQty?: number;
  warehouseId?: string | null;
  materialRequests?: VisualizerLinkedDocDto[];
}

export interface WorkOrderChartDatasetDto {
  name?: string;
  values?: number[];
}

export interface WorkOrderConsumedMaterialsReportDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  rows?: WorkOrderConsumedMaterialsRowDto[];
  totalWorkOrders?: number;
  totalRawMaterialLines?: number;
  totalExtraConsumedItems?: number;
  totalRequiredQty?: number;
  totalConsumedQty?: number;
  totalExtraConsumedQty?: number;
  totalReturnedQty?: number;
}

export interface WorkOrderConsumedMaterialsRequestDto {
  companyId?: string;
  fromDate?: string | null;
  toDate?: string | null;
  workOrderId?: string | null;
  productionItemId?: string | null;
  status?: WorkOrderStatus | null;
  showExtraConsumedMaterialsOnly?: boolean;
}

export interface WorkOrderConsumedMaterialsRowDto {
  workOrderId?: string;
  workOrderNumber?: string;
  status?: string;
  productionItemId?: string;
  productionItemCode?: string;
  productionItemName?: string;
  qtyToProduce?: number;
  producedQty?: number;
  rawMaterialItemId?: string;
  rawMaterialItemCode?: string;
  rawMaterialName?: string;
  stockUom?: string;
  requiredQty?: number;
  transferredQty?: number;
  consumedQty?: number;
  extraConsumedQty?: number;
  returnedQty?: number;
  isAdditionalItem?: boolean;
}

export interface WorkOrderStockItemDetailDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  requiredQty?: number;
  availableQty?: number;
  buildableQty?: number;
  isInStock?: boolean;
}

export interface WorkOrderStockReportDto {
  companyId?: string;
  rows?: WorkOrderStockReportRowDto[];
  totalWorkOrders?: number;
  readyToBuildCount?: number;
  notReadyCount?: number;
  totalBuildableQty?: number;
}

export interface WorkOrderStockReportRequestDto {
  companyId?: string;
  warehouseId?: string | null;
  workOrderId?: string | null;
  itemId?: string | null;
  readyToBuildOnly?: boolean;
}

export interface WorkOrderStockReportRowDto {
  workOrderId?: string;
  workOrderNumber?: string;
  status?: string;
  bomId?: string;
  bomNumber?: string;
  description?: string | null;
  productionItemId?: string;
  productionItemCode?: string;
  productionItemName?: string;
  sourceWarehouseId?: string | null;
  sourceWarehouseName?: string | null;
  qtyToBuild?: number;
  requiredItemsCount?: number;
  inStockItemsCount?: number;
  buildableQty?: number;
  readyToBuild?: boolean;
  componentDetails?: WorkOrderStockItemDetailDto[];
}

export interface WorkOrderSummaryChartDto {
  chartType?: string;
  labels?: string[];
  datasets?: WorkOrderChartDatasetDto[];
}

export interface WorkOrderSummaryDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  rows?: WorkOrderSummaryRowDto[];
  chart?: WorkOrderSummaryChartDto;
  totalWorkOrders?: number;
  totalProduceQty?: number;
  totalProducedQty?: number;
}

export interface WorkOrderSummaryRequestDto {
  companyId?: string;
  fromDate?: string;
  toDate?: string;
  basedOn?: string;
  workOrderIds?: string[] | null;
  productionItemIds?: string[] | null;
  salesOrderIds?: string[] | null;
  status?: WorkOrderStatus | null;
  age?: number;
  chartsBasedOn?: string;
}

export interface WorkOrderSummaryRowDto {
  id?: string;
  workOrderNumber?: string;
  status?: string;
  statusCode?: WorkOrderStatus;
  productionItemId?: string;
  productionItemCode?: string;
  productionItemName?: string;
  qty?: number;
  producedQty?: number;
  actualFinishedGoods?: string | null;
  salesOrderId?: string | null;
  salesOrderNumber?: string | null;
  creationTime?: string;
  plannedStartDate?: string | null;
  plannedEndDate?: string | null;
  actualStartDate?: string | null;
  actualEndDate?: string | null;
  age?: number;
  leadTime?: number | null;
}

export interface WorkstationTypeCostDto {
  component?: string;
  operatingCost?: number;
}

export interface WorkstationTypeDto extends EntityDto<string> {
  name?: string;
  description?: string | null;
  hourRate?: number;
  costs?: WorkstationTypeCostDto[];
}

export interface ActiveJobOnWorkstationDto {
  jobCardId?: string;
  workOrderNumber?: string | null;
  itemName?: string | null;
  operationName?: string | null;
  forQuantity?: number;
  completedQty?: number;
  plannedTimeInMins?: number;
  actualTimeInMins?: number;
  status?: number;
}

export interface AlternativeFinishedGoodItemDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
}

export interface AlternativeFinishedGoodsDetailsDto {
  alternativeItems?: AlternativeFinishedGoodItemDto[];
  availableQty?: number;
}

export interface BatchCreateWorkOrdersResultDto {
  createdCount?: number;
  skippedCount?: number;
  workOrders?: CreatedWorkOrderInfo[];
}

export interface BomChildRowDiffDto {
  tableName?: string;
  itemId?: string | null;
  itemCode?: string | null;
  itemName?: string | null;
  quantity?: number;
  rate?: number;
  amount?: number;
  uom?: string | null;
  operationId?: string | null;
  operationName?: string | null;
  timeInMins?: number | null;
  operatingCost?: number | null;
  sequenceId?: number | null;
}

export interface BomDiffRequestDto {
  bomId1: string;
  bomId2: string;
}

export interface BomDiffResultDto {
  bomId1?: string;
  bomNumber1?: string;
  bomId2?: string;
  bomNumber2?: string;
  headerChanges?: BomFieldChangeDto[];
  rowChanges?: BomRowChangedDto[];
  addedRows?: BomChildRowDiffDto[];
  removedRows?: BomChildRowDiffDto[];
}

export interface BomDto extends AuditedEntityDto<string> {
  bomNumber?: string;
  itemId?: string;
  itemName?: string | null;
  quantity?: number;
  uom?: string | null;
  companyId?: string;
  isActive?: boolean;
  isDefault?: boolean;
  withOperations?: boolean;
  isPhantomBom?: boolean;
  fgBasedOperatingCost?: boolean;
  operatingCostPerBomQuantity?: number;
  totalMaterialCost?: number;
  operatingCost?: number;
  secondaryItemsCost?: number;
  totalCost?: number;
  processLossPercentage?: number;
  fgCostAllocationPercentage?: number;
  scrapWarehouseId?: string | null;
  setQtyBasedOnPercentage?: boolean;
  items?: BomItemDto[];
  operations?: BomOperationDto[];
  secondaryItems?: BomSecondaryItemDto[];
}

export interface BomFieldChangeDto {
  fieldName?: string;
  fieldLabel?: string;
  oldValue?: string | null;
  newValue?: string | null;
}

export interface BomItemDto {
  id?: string;
  itemId?: string;
  itemName?: string;
  quantity?: number;
  uom?: string | null;
  rate?: number;
  amount?: number;
  percentage?: number;
  isBalanceItem?: boolean;
  doNotExplode?: boolean;
  subBomId?: string | null;
  setRateOfSubAssemblyItemBasedOnBom?: boolean;
}

export interface BomOperationDto {
  id?: string;
  operationId?: string;
  workstationId?: string | null;
  workstationTypeId?: string | null;
  sequenceId?: number;
  timeInMins?: number;
  operatingCost?: number;
  batchSize?: number;
  fixedTime?: number;
  description?: string | null;
  isSubcontracted?: boolean;
  qualityInspectionRequired?: boolean;
  batchSplit?: boolean;
  weightPerPiece?: number | null;
  setCostBasedOnBomQty?: boolean;
  costPerUnit?: number;
  targetWarehouseId?: string | null;
}

export interface BomRowChangedDto {
  tableName?: string;
  rowIndex?: number;
  identifier?: string;
  changes?: BomFieldChangeDto[];
}

export interface BomSecondaryItemDto {
  id?: string;
  itemId?: string;
  itemName?: string | null;
  secondaryItemType?: SecondaryItemType;
  valuationType?: SecondaryItemValuationType;
  quantity?: number;
  effectiveQuantity?: number;
  stockUom?: string | null;
  rate?: number;
  amount?: number;
  costAllocationPercentage?: number;
  processLossPercentage?: number;
  warehouseId?: string | null;
}

export interface CompletedWorkOrderItemDto {
  workOrderId?: string;
  workOrderNumber?: string;
  creationTime?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  quantity?: number;
  producedQuantity?: number;
  processLossQty?: number;
  status?: number;
  statusLabel?: string;
  plannedStartDate?: string | null;
  plannedEndDate?: string | null;
  actualStartDate?: string | null;
  actualEndDate?: string | null;
}

export interface ConsumptionItemDto {
  itemId: string;
  quantity: number;
  warehouseId?: string | null;
  batchId?: string | null;
}

export interface CreateBomDto {
  itemId: string;
  quantity?: number;
  uom?: string | null;
  companyId: string;
  isDefault?: boolean;
  withOperations?: boolean;
  isPhantomBom?: boolean;
  fgBasedOperatingCost?: boolean;
  operatingCostPerBomQuantity?: number;
  sourceWarehouseId?: string | null;
  targetWarehouseId?: string | null;
  routingId?: string | null;
  scrapWarehouseId?: string | null;
  processLossPercentage?: number;
  fgCostAllocationPercentage?: number | null;
  setQtyBasedOnPercentage?: boolean;
  items?: CreateBomItemDto[];
  operations?: CreateBomOperationDto[];
  secondaryItems?: CreateBomSecondaryItemDto[];
}

export interface CreateBomItemDto {
  itemId: string;
  itemName: string;
  quantity?: number;
  uom?: string | null;
  rate?: number;
  percentage?: number;
  isBalanceItem?: boolean;
  doNotExplode?: boolean;
  subBomId?: string | null;
  setRateOfSubAssemblyItemBasedOnBom?: boolean;
}

export interface CreateBomOperationDto {
  operationId: string;
  workstationId?: string | null;
  workstationTypeId?: string | null;
  sequenceId?: number;
  timeInMins?: number;
  batchSize?: number;
  fixedTime?: number;
  description?: string | null;
  isSubcontracted?: boolean;
  qualityInspectionRequired?: boolean;
  batchSplit?: boolean;
  weightPerPiece?: number | null;
  workstationHourRate?: number;
  finishedGoodItemId?: string | null;
  setCostBasedOnBomQty?: boolean;
  targetWarehouseId?: string | null;
}

export interface CreateBomSecondaryItemDto {
  itemId: string;
  itemName?: string | null;
  secondaryItemType?: SecondaryItemType;
  valuationType?: SecondaryItemValuationType;
  quantity?: number;
  stockUom?: string | null;
  rate?: number;
  costAllocationPercentage?: number;
  processLossPercentage?: number;
  warehouseId?: string | null;
}

export interface CreateDisassemblyDto {
  workOrderId: string;
  quantity: number;
  sourceStockEntryId?: string | null;
}

export interface CreateFgConversionEntryDto {
  workOrderId: string;
  alternativeItemId: string;
  quantity?: number;
}

export interface CreateManufactureStockEntryDto {
  workOrderId: string;
  fgQuantity: number;
  processLossQty?: number;
}

export interface CreateMaterialConsumptionDto {
  workOrderId: string;
  items: ConsumptionItemDto[];
}

export interface CreateOperationDto {
  name?: string;
  description?: string | null;
  workstationId?: string | null;
  workstationType?: string | null;
  workstationTypeId?: string | null;
  createJobCardBasedOnBatchSize?: boolean;
  batchSize?: number;
  isCorrectiveOperation?: boolean;
  isActive?: boolean;
  subOperations?: CreateSubOperationDto[];
}

export interface CreateRoutingDto {
  name?: string;
  isDisabled?: boolean;
  operations?: CreateRoutingOperationDto[];
}

export interface CreateRoutingOperationDto {
  operationId?: string;
  sequenceId?: number;
  timeInMins?: number;
  workstationId?: string | null;
  batchSplit?: boolean;
  weightPerPiece?: number | null;
}

export interface CreateSubOperationDto {
  operationId: string;
  timeInMins?: number;
  description?: string | null;
}

export interface CreateWorkOrderDto {
  itemId: string;
  bomId: string;
  quantity: number;
  companyId: string;
  batchSize?: number;
  plannedOperatingCost?: number;
  actualOperatingCost?: number;
  additionalOperatingCost?: number;
  correctiveOperationCost?: number;
  totalOperatingCost?: number;
  salesOrderId?: string | null;
  salesOrderItemId?: string | null;
  productionPlanId?: string | null;
  productionPlanItemId?: string | null;
  productionPlanSubAssemblyItemId?: string | null;
  materialRequestId?: string | null;
  materialRequestItemId?: string | null;
  sourceWarehouseId?: string | null;
  wipWarehouseId?: string | null;
  fgWarehouseId?: string | null;
  scrapWarehouseId?: string | null;
  plannedStartDate?: string | null;
  plannedEndDate?: string | null;
  skipTransfer?: boolean;
  fromWipWarehouse?: boolean;
  reserveStock?: boolean;
  notes?: string | null;
}

export interface CreateWorkstationCostDto {
  component?: string;
  operatingCost?: number;
}

export interface CreateWorkstationDto {
  companyId?: string;
  name?: string;
  workstationType?: string | null;
  workstationTypeId?: string | null;
  productionCapacity?: number;
  description?: string | null;
  costs?: CreateWorkstationCostDto[];
  workingHours?: CreateWorkstationWorkingHourDto[];
}

export interface CreateWorkstationWorkingHourDto {
  dayOfWeek?: string;
  startTime?: string;
  endTime?: string;
  isEnabled?: boolean;
}

export interface CreatedWorkOrderInfo {
  workOrderId?: string;
  workOrderNumber?: string;
  itemName?: string | null;
  quantity?: number;
}

export interface DisassemblyResultDto {
  stockEntryId?: string;
  entryNumber?: string;
  disassembledQty?: number;
  itemCount?: number;
  remainingDisassemblable?: number;
}

export interface GetWorkOrderListDto extends PagedAndSortedResultRequestDto {
  status?: WorkOrderStatus | null;
  filter?: string | null;
  companyId?: string | null;
  fromDate?: string | null;
  toDate?: string | null;
}

export interface MaterialAvailabilityDto {
  itemId?: string;
  itemName?: string;
  itemCode?: string;
  requiredQty?: number;
  transferredQty?: number;
  pendingQty?: number;
  availableQty?: number;
  shortage?: number;
  hasSufficientStock?: boolean;
  warehouseId?: string;
}

export interface MaterialConsumptionResultDto {
  stockEntryId?: string;
  entryNumber?: string;
  totalConsumedValue?: number;
  itemCount?: number;
}

export interface MaterialShortageAcrossOrdersDto {
  items?: MaterialShortageItemDto[];
  totalItemsShort?: number;
  totalAffectedOrders?: number;
  totalShortageValue?: number;
}

export interface MaterialShortageItemDto {
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  totalRequired?: number;
  totalAvailable?: number;
  shortageQty?: number;
  affectedWorkOrders?: number;
  mostUrgentWO?: string;
}

export interface OpenWorkOrderItemDto {
  workOrderId?: string;
  workOrderNumber?: string;
  creationTime?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  quantity?: number;
  producedQuantity?: number;
  remainingQuantity?: number;
  status?: number;
  statusLabel?: string;
  plannedStartDate?: string | null;
  plannedEndDate?: string | null;
}

export interface OperationDto extends EntityDto<string> {
  name?: string;
  description?: string | null;
  workstationId?: string | null;
  workstationType?: string | null;
  workstationTypeId?: string | null;
  createJobCardBasedOnBatchSize?: boolean;
  batchSize?: number;
  isCorrectiveOperation?: boolean;
  isActive?: boolean;
  totalOperationTime?: number;
  subOperations?: SubOperationDto[];
}

export interface ProductionCostBreakdownDto {
  workOrderId?: string;
  workOrderNumber?: string | null;
  itemId?: string;
  itemName?: string | null;
  producedQty?: number;
  totalRmCost?: number;
  processLossQty?: number;
  processLossValue?: number;
  additionalCosts?: number;
  totalProductionCost?: number;
  fgUnitCost?: number;
  bomStandardCost?: number;
  costVariance?: number;
  costVariancePercent?: number;
}

export interface ProductionScheduleDto {
  items?: ProductionScheduleItemDto[];
  totalOrders?: number;
  notStarted?: number;
  inProcess?: number;
  completed?: number;
  overdue?: number;
  overallCompletionRate?: number;
}

export interface ProductionScheduleItemDto {
  workOrderId?: string;
  workOrderNumber?: string;
  itemName?: string;
  quantity?: number;
  producedQuantity?: number;
  percentComplete?: number;
  status?: number;
  statusLabel?: string;
  plannedStartDate?: string | null;
  plannedEndDate?: string | null;
  actualStartDate?: string | null;
  actualEndDate?: string | null;
  isOverdue?: boolean;
  daysOverdue?: number;
  statusColor?: string;
}

export interface ReplaceBomDto {
  currentBomId: string;
  newBomId: string;
}

export interface ReplaceBomResultDto {
  updatedBomItemCount?: number;
  recostedBomCount?: number;
}

export interface RoutingDto extends EntityDto<string> {
  name?: string;
  isDisabled?: boolean;
  operations?: RoutingOperationDto[];
}

export interface RoutingOperationDto {
  id?: string;
  operationId?: string;
  sequenceId?: number;
  timeInMins?: number;
  workstationId?: string | null;
  operatingCost?: number;
  batchSplit?: boolean;
  weightPerPiece?: number | null;
}

export interface StockEntryResultDto {
  stockEntryId?: string;
  entryNumber?: string | null;
  entryType?: string | null;
  itemCount?: number;
  totalValue?: number;
}

export interface SubOperationDto {
  id?: string;
  operationId?: string;
  timeInMins?: number;
  description?: string | null;
}

export interface SubcontractingBomItemLineDto {
  itemId?: string;
  itemName?: string;
  itemCode?: string;
  requiredQty?: number;
  rate?: number;
  uom?: string;
  sourceWarehouseId?: string | null;
}

export interface SubcontractingBomItemsDto {
  bomId?: string | null;
  bomNumber?: string | null;
  fgItemId?: string | null;
  fgQty?: number;
  sourceWarehouseId?: string | null;
  items?: SubcontractingBomItemLineDto[];
}

export interface WorkOrderDto extends AuditedEntityDto<string> {
  workOrderNumber?: string;
  status?: WorkOrderStatus;
  itemId?: string;
  itemName?: string | null;
  bomId?: string;
  quantity?: number;
  producedQuantity?: number;
  disassembledQuantity?: number;
  materialTransferred?: number;
  processLossQty?: number;
  processLossPercentage?: number;
  effectiveFgQuantity?: number;
  percentComplete?: number;
  companyId?: string;
  salesOrderId?: string | null;
  salesOrderItemId?: string | null;
  productionPlanId?: string | null;
  productionPlanItemId?: string | null;
  productionPlanSubAssemblyItemId?: string | null;
  materialRequestId?: string | null;
  materialRequestItemId?: string | null;
  plannedStartDate?: string | null;
  plannedEndDate?: string | null;
  actualStartDate?: string | null;
  actualEndDate?: string | null;
  leadTime?: number | null;
  batchSize?: number;
  plannedOperatingCost?: number;
  actualOperatingCost?: number;
  additionalOperatingCost?: number;
  correctiveOperationCost?: number;
  totalOperatingCost?: number;
  sourceWarehouseId?: string | null;
  wipWarehouseId?: string | null;
  fgWarehouseId?: string | null;
  scrapWarehouseId?: string | null;
  notes?: string | null;
  skipTransfer?: boolean;
  fromWipWarehouse?: boolean;
  reserveStock?: boolean;
  overproductionPercentage?: number;
  transferExtraMaterialsPercentage?: number;
  requiredItems?: WorkOrderItemDto[];
}

export interface WorkOrderInProgressItemDto {
  workOrderId?: string;
  workOrderNumber?: string;
  creationTime?: string;
  itemId?: string;
  itemCode?: string;
  itemName?: string;
  quantity?: number;
  producedQuantity?: number;
  processLossQty?: number;
  remainingQuantity?: number;
  status?: number;
  statusLabel?: string;
  plannedStartDate?: string | null;
  plannedEndDate?: string | null;
  stockEntryCount?: number;
}

export interface WorkOrderItemDto {
  id?: string;
  itemId?: string;
  itemName?: string;
  requiredQuantity?: number;
  transferredQuantity?: number;
  consumedQuantity?: number;
  stockReservedQty?: number;
  availableQtyAtSourceWarehouse?: number;
  availableQtyAtWipWarehouse?: number;
  isAdditionalItem?: boolean;
  voucherDetailReference?: string | null;
}

export interface WorkOrderJobCardDto {
  id?: string;
  sequenceId?: number;
  operationId?: string;
  status?: number;
  forQuantity?: number;
  completedQty?: number;
  totalTimeInMins?: number;
  plannedTimeInMins?: number;
  operationName?: string | null;
}

export interface WorkOrderMaterialReadinessDto {
  workOrderId?: string;
  workOrderNumber?: string;
  itemName?: string;
  isReady?: boolean;
  isPartial?: boolean;
  hasShortage?: boolean;
  totalMaterials?: number;
  materialsAvailable?: number;
  materialsShort?: number;
  totalShortageValue?: number;
  readinessStatus?: string;
}

export interface WorkstationCostDto {
  name?: string;
  amount?: number;
}

export interface WorkstationDto extends EntityDto<string> {
  name?: string;
  workstationType?: string | null;
  workstationTypeId?: string | null;
  productionCapacity?: number;
  hourRate?: number;
  description?: string | null;
  isActive?: boolean;
  holidayListId?: string | null;
  costs?: WorkstationCostDto[];
  workingHours?: WorkstationWorkingHourDto[];
}

export interface WorkstationUtilizationDto {
  workstationId?: string;
  workstationName?: string;
  workstationType?: string | null;
  productionCapacity?: number;
  activeJobCards?: number;
  utilizationPercent?: number;
  totalPlannedMinutes?: number;
  totalActualMinutes?: number;
  status?: string;
  activeJobs?: ActiveJobOnWorkstationDto[];
}

export interface WorkstationWorkingHourDto extends EntityDto<string> {
  dayOfWeek?: string;
  startTime?: string;
  endTime?: string;
  isEnabled?: boolean;
}
