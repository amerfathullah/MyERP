import type { BlanketOrderDto, CreateBlanketOrderDto, GetActiveBlanketOrdersInput } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';

@Injectable({
  providedIn: 'root',
})
export class BlanketOrderService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/blanket-order/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  close = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/blanket-order/${id}/close`,
    },
      { apiName: this.apiName,...config });
  

  
  closeItem = (id: string, itemId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/blanket-order/${id}/close-item/${itemId}`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateBlanketOrderDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/blanket-order',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/blanket-order/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getActiveForParty = (input: GetActiveBlanketOrdersInput, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/blanket-order/active-for-party',
      params: { companyId: input.companyId, orderType: input.orderType, partyId: input.partyId, leadId: input.leadId, prospectId: input.prospectId, itemId: input.itemId, transactionDate: input.transactionDate, currency: input.currency, filter: input.filter, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<BlanketOrderDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/blanket-order',
      params: { companyId: input.companyId, filter: input.filter, status: input.status, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  reopen = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/blanket-order/${id}/reopen`,
    },
      { apiName: this.apiName,...config });
  

  
  reopenItem = (id: string, itemId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/blanket-order/${id}/reopen-item/${itemId}`,
    },
      { apiName: this.apiName,...config });
  

  
  submit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BlanketOrderDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/blanket-order/${id}/submit`,
    },
      { apiName: this.apiName,...config });
}
