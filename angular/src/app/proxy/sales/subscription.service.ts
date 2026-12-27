import type {
  CreateSubscriptionDto,
  GeneratedInvoiceDto,
  PlanDimensionsDto,
  SubscriptionDto,
  SubscriptionInvoiceListItemDto,
  UpdateSubscriptionDto,
} from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';

@Injectable({
  providedIn: 'root',
})
export class SubscriptionService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  advancePeriod = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/advance-period`,
    },
      { apiName: this.apiName,...config });
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateSubscriptionDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/subscription',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  generateCatchUpInvoices = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, GeneratedInvoiceDto[]>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/generate-catch-up-invoices`,
    },
      { apiName: this.apiName,...config });
  

  
  generateInvoice = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, GeneratedInvoiceDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/generate-invoice`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getInvoices = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionInvoiceListItemDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/invoices`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<SubscriptionDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/subscription',
      params: { companyId: input.companyId, filter: input.filter, status: input.status, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getPlanDimensions = (itemId: string, companyId: string, partyType?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PlanDimensionsDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/subscription/plan-dimensions',
      params: { itemId, companyId, partyType },
    },
      { apiName: this.apiName,...config });
  

  
  pause = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/pause`,
    },
      { apiName: this.apiName,...config });
  

  
  reactivate = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/reactivate`,
    },
      { apiName: this.apiName,...config });
  

  
  restart = (id: string, restartDate?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/restart`,
      params: { restartDate },
    },
      { apiName: this.apiName,...config });
  

  
  syncStatus = (id: string, asOfDate?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}/sync-status`,
      params: { asOfDate },
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: UpdateSubscriptionDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SubscriptionDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/subscription/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
