import type { MaterialRequestType } from '../material-request-type.enum';
import type { PagedAndSortedResultRequestDto } from '@abp/ng.core';
import type { DocumentStatus } from '../../core/document-status.enum';

export interface CreateMaterialRequestDto {
  companyId: string;
  requestType: MaterialRequestType;
  requestDate: string;
  requiredByDate?: string | null;
  projectId?: string | null;
  workOrderId?: string | null;
  jobCardId?: string | null;
  sourceWarehouseId?: string | null;
  targetWarehouseId?: string | null;
  notes?: string | null;
  items?: CreateMaterialRequestItemDto[];
}

export interface CreateMaterialRequestItemDto {
  itemId: string;
  itemName: string;
  quantity: number;
  uom?: string;
  conversionFactor?: number;
  warehouseId?: string | null;
  salesOrderId?: string | null;
  salesOrderItemId?: string | null;
  projectId?: string | null;
  productionPlanId?: string | null;
  productionPlanMrItemId?: string | null;
  jobCardItemId?: string | null;
  priceListRate?: number;
  rate?: number;
  amount?: number;
}

export interface GetMaterialRequestListDto extends PagedAndSortedResultRequestDto {
  requestType?: MaterialRequestType | null;
  companyId?: string | null;
  filter?: string | null;
  status?: string | null;
}

export interface MaterialRequestDto {
  id?: string;
  requestNumber?: string | null;
  requestType?: MaterialRequestType;
  status?: DocumentStatus;
  requestDate?: string;
  requiredByDate?: string | null;
  companyId?: string;
  projectId?: string | null;
  workOrderId?: string | null;
  jobCardId?: string | null;
  sourceWarehouseId?: string | null;
  targetWarehouseId?: string | null;
  notes?: string | null;
  creationTime?: string;
  perOrdered?: number;
  perReceived?: number;
  items?: MaterialRequestItemDto[];
}

export interface MaterialRequestItemDto {
  id?: string;
  itemId?: string;
  itemName?: string | null;
  quantity?: number;
  orderedQuantity?: number;
  receivedQuantity?: number;
  uom?: string | null;
  conversionFactor?: number;
  stockQty?: number;
  warehouseId?: string | null;
  salesOrderId?: string | null;
  salesOrderItemId?: string | null;
  projectId?: string | null;
  productionPlanId?: string | null;
  productionPlanMrItemId?: string | null;
  jobCardItemId?: string | null;
  priceListRate?: number;
  rate?: number;
  amount?: number;
}

export interface MrFulfillmentStatusDto {
  materialRequestId?: string;
  isFullyFulfilled?: boolean;
  items?: MrItemFulfillmentDto[];
}

export interface MrItemFulfillmentDto {
  itemId?: string;
  requestedQty?: number;
  orderedQty?: number;
  receivedQty?: number;
  pendingQty?: number;
  perOrdered?: number;
  perReceived?: number;
}
