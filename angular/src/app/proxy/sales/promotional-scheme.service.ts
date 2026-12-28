import type { CreateUpdatePromotionalSchemeDto, PricingRuleDto, PromotionalSchemeDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';

@Injectable({
  providedIn: 'root',
})
export class PromotionalSchemeService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  create = (input: CreateUpdatePromotionalSchemeDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PromotionalSchemeDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/promotional-scheme',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/promotional-scheme/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PromotionalSchemeDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/promotional-scheme/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getGeneratedPricingRules = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PricingRuleDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/promotional-scheme/${id}/generated-pricing-rules`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<PromotionalSchemeDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/promotional-scheme',
      params: { companyId: input.companyId, filter: input.filter, status: input.status, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  regeneratePricingRules = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PromotionalSchemeDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/promotional-scheme/${id}/regenerate-pricing-rules`,
    },
      { apiName: this.apiName,...config });
  

  
  setDisabled = (id: string, isDisabled: boolean, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PromotionalSchemeDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/promotional-scheme/${id}/set-disabled`,
      params: { isDisabled },
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: CreateUpdatePromotionalSchemeDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PromotionalSchemeDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/promotional-scheme/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
