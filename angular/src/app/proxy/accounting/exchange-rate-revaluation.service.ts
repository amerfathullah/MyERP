import type { CreateRevaluationDto, ExchangeRateRevaluationDetailDto, ExchangeRateRevaluationDto, GetExchangeRateRevaluationListDto, RevaluationAccountDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class ExchangeRateRevaluationService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ExchangeRateRevaluationDetailDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/exchange-rate-revaluation/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateRevaluationDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ExchangeRateRevaluationDetailDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/exchange-rate-revaluation',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createJournals = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ExchangeRateRevaluationDetailDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/exchange-rate-revaluation/${id}/journals`,
    },
      { apiName: this.apiName,...config });
  

  
  createReversals = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ExchangeRateRevaluationDetailDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/exchange-rate-revaluation/${id}/reversals`,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/exchange-rate-revaluation/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ExchangeRateRevaluationDetailDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/exchange-rate-revaluation/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getEligibleAccounts = (companyId: string, postingDate: string, roundingLossAllowance: number, config?: Partial<Rest.Config>) =>
    this.restService.request<any, RevaluationAccountDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/exchange-rate-revaluation/eligible-accounts/${companyId}`,
      params: { postingDate, roundingLossAllowance },
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: GetExchangeRateRevaluationListDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<ExchangeRateRevaluationDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/exchange-rate-revaluation',
      params: { companyId: input.companyId, status: input.status, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  submit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ExchangeRateRevaluationDetailDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/exchange-rate-revaluation/${id}/submit`,
    },
      { apiName: this.apiName,...config });
}
