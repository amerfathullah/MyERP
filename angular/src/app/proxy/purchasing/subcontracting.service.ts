import type { CreateSubcontractingOrderDto, CreateSubcontractingReceiptDto, CreateSubcontractingReceiptReturnDto, GetScoListDto, RmTransferResultDto, SubcontractingOrderDto, SubcontractingOrderSummaryDto, SubcontractingReceiptDto, SubcontractingReceiptSummaryDto, UpdateSubcontractingOrderWarehousesDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class SubcontractingService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancelOrder = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/cancel-order`,
    },
      { apiName: this.apiName,...config });
  

  
  cancelReceipt = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingReceiptDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/cancel-receipt`,
    },
      { apiName: this.apiName,...config });
  

  
  closeOrder = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/close-order`,
    },
      { apiName: this.apiName,...config });
  

  
  createOrder = (input: CreateSubcontractingOrderDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/subcontracting/order',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createReceipt = (input: CreateSubcontractingReceiptDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingReceiptDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/subcontracting/receipt',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createReceiptReturn = (input: CreateSubcontractingReceiptReturnDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingReceiptDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/subcontracting/receipt-return',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createRmTransferStockEntry = (scoId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, RmTransferResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/rm-transfer-stock-entry/${scoId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getOrder = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingOrderDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/order`,
    },
      { apiName: this.apiName,...config });
  

  
  getOrderList = (input: GetScoListDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<SubcontractingOrderDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/subcontracting/order-list',
      params: { status: input.status, companyId: input.companyId, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getOrderSummary = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingOrderSummaryDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/order-summary`,
    },
      { apiName: this.apiName,...config });
  

  
  getReceiptSummary = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingReceiptSummaryDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/receipt-summary`,
    },
      { apiName: this.apiName,...config });
  

  
  getReceiptsForOrder = (subcontractingOrderId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingReceiptDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/receipts-for-order/${subcontractingOrderId}`,
    },
      { apiName: this.apiName,...config });
  

  
  reopenOrder = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/reopen-order`,
    },
      { apiName: this.apiName,...config });
  

  
  submitOrder = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/submit-order`,
    },
      { apiName: this.apiName,...config });
  

  
  submitReceipt = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingReceiptDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/submit-receipt`,
    },
      { apiName: this.apiName,...config });
  

  
  updateOrderWarehouses = (id: string, input: UpdateSubcontractingOrderWarehousesDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubcontractingOrderDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/subcontracting/${id}/order-warehouses`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
