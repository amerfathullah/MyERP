import type { CreateSalesOrderDto, DeliveryScheduleEntryDto, OrderPaymentDto, SalesOrderDto, SalesOrderTrackingBoardDto, SalesTeamAllocationInputDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';
import type { PurchaseOrderDto, UpdateOrderItemsDto, UpdateOrderItemsResultDto } from '../purchasing/models';
import type { BulkOperationResultDto, CompanyFilteredPagedRequestDto } from '../shared/models';

@Injectable({
  providedIn: 'root',
})
export class SalesOrderService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  bulkSubmit = (ids: readonly string[], config?: Partial<Rest.Config>) =>
    this.restService.request<any, BulkOperationResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/sales-order/bulk-submit',
      body: ids,
    },
      { apiName: this.apiName,...config });
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  close = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/close`,
    },
      { apiName: this.apiName,...config });
  

  
  closeItem = (id: string, itemId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/close-item/${itemId}`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateSalesOrderDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/sales-order',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createInterCompanyPurchaseOrder = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PurchaseOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/inter-company-purchase-order`,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/sales-order/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  generateDeliverySchedule = (orderId: string, itemId: string, frequency: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, DeliveryScheduleEntryDto[]>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/sales-order/generate-delivery-schedule',
      params: { orderId, itemId, frequency },
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getBillableSalesOrders = (customerId?: string, companyId?: string, itemId?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/sales-order/billable-sales-orders',
      params: { customerId, companyId, itemId },
    },
      { apiName: this.apiName,...config });
  

  
  getDeliverySchedule = (orderId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, DeliveryScheduleEntryDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/delivery-schedule/${orderId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<SalesOrderDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/sales-order',
      params: { companyId: input.companyId, filter: input.filter, status: input.status, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getOrderPayments = (orderId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, OrderPaymentDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/order-payments/${orderId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getTrackingBoard = (companyId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderTrackingBoardDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/tracking-board/${companyId}`,
    },
      { apiName: this.apiName,...config });
  

  
  reopen = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/reopen`,
    },
      { apiName: this.apiName,...config });
  

  
  reopenItem = (id: string, itemId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/reopen-item/${itemId}`,
    },
      { apiName: this.apiName,...config });
  

  
  submit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/submit`,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: CreateSalesOrderDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  updateItems = (id: string, input: UpdateOrderItemsDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, UpdateOrderItemsResultDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/items`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  updateSalesTeam = (id: string, input: readonly SalesTeamAllocationInputDto[], config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalesOrderDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/sales-order/${id}/sales-team`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
