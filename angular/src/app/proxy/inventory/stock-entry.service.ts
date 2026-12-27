import type { CreateStockEntryDto, CreateTransitTransferDto, ManufactureItemsDto, MapRawMaterialsToFinishedGoodsInput, MaterialRequestItemsForSeDto, PendingTransitTransferDto, StockEntryDto, StockEntryFgMappingDto } from './models';
import type { StockEntryType } from './stock-entry-type.enum';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';
import type { PutawayAllocationResultDto, PutawayItemInput } from '../purchasing/models';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';

@Injectable({
  providedIn: 'root',
})
export class StockEntryService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  autoPickBatches = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/${id}/auto-pick-batches`,
    },
      { apiName: this.apiName,...config });
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateStockEntryDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/stock-entry',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createMaterialTransferForManufacture = (workOrderId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/material-transfer-for-manufacture/${workOrderId}`,
    },
      { apiName: this.apiName,...config });
  

  
  createReceiveAtWarehouse = (outgoingStockEntryId: string, destinationWarehouseId: string, postingDate: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/stock-entry/receive-at-warehouse',
      params: { outgoingStockEntryId, destinationWarehouseId, postingDate },
    },
      { apiName: this.apiName,...config });
  

  
  createTransitTransfer = (input: CreateTransitTransferDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/stock-entry/transit-transfer',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/stock-entry/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getFinishedGoodMapping = (stockEntryId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryFgMappingDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/finished-good-mapping/${stockEntryId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getItemsFromMaterialRequest = (materialRequestId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, MaterialRequestItemsForSeDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/items-from-material-request/${materialRequestId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<StockEntryDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/stock-entry',
      params: { companyId: input.companyId, filter: input.filter, status: input.status, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getManufactureItems = (workOrderId: string, produceQty: number, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ManufactureItemsDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/manufacture-items/${workOrderId}`,
      params: { produceQty },
    },
      { apiName: this.apiName,...config });
  

  
  getPendingTransitTransfers = (companyId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PendingTransitTransferDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/pending-transit-transfers/${companyId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getUomConversionFactor = (itemId: string, uom: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, number>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/uom-conversion-factor/${itemId}`,
      params: { uom },
    },
      { apiName: this.apiName,...config });
  

  
  mapRawMaterialsToFinishedGoods = (stockEntryId: string, input: MapRawMaterialsToFinishedGoodsInput, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryFgMappingDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/map-raw-materials-to-finished-goods/${stockEntryId}`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  post = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  submit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/${id}/submit`,
    },
      { apiName: this.apiName,...config });
  

  
  suggestPutawayAllocations = (companyId: string, entryType: StockEntryType, items: readonly PutawayItemInput[], config?: Partial<Rest.Config>) =>
    this.restService.request<any, PutawayAllocationResultDto[]>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/suggest-putaway-allocations/${companyId}`,
      params: { entryType },
      body: items,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: CreateStockEntryDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, StockEntryDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/stock-entry/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
