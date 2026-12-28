import type { CreateRevaluationDto, EligibleAccountDto, ExchangeRateRevaluationDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class ExchangeRateRevaluationService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  createRevaluation = (input: CreateRevaluationDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ExchangeRateRevaluationDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/exchange-rate-revaluation/revaluation',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createReversal = (revaluationJournalEntryId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, string>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/exchange-rate-revaluation/reversal/${revaluationJournalEntryId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getEligibleAccounts = (companyId: string, companyCurrency?: string, postingDate?: string, roundingLossAllowance: number = 0, config?: Partial<Rest.Config>) =>
    this.restService.request<any, EligibleAccountDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/exchange-rate-revaluation/eligible-accounts/${companyId}`,
      params: { companyCurrency, postingDate, roundingLossAllowance },
    },
      { apiName: this.apiName,...config });
  

  
  getList = (companyId: string, maxResultCount: number = 20, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<ExchangeRateRevaluationDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/exchange-rate-revaluation',
      params: { companyId, maxResultCount },
    },
      { apiName: this.apiName,...config });
}
