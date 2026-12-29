import type { AutoMatchResultDto, BankTransactionRuleDto, CreateBankTransactionRuleDto, EvaluateRulesDto } from './models';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class BankTransactionRuleService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  create = (input: CreateBankTransactionRuleDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BankTransactionRuleDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/bank-transaction-rule',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  disable = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: `/api/app/bank-transaction-rule/${id}/disable`,
    },
      { apiName: this.apiName,...config });
  

  
  enable = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: `/api/app/bank-transaction-rule/${id}/enable`,
    },
      { apiName: this.apiName,...config });
  

  
  evaluateRules = (input: EvaluateRulesDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AutoMatchResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/bank-transaction-rule/evaluate-rules',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<BankTransactionRuleDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/bank-transaction-rule',
      params: {
        companyId: input.companyId,
        filter: input.filter,
        status: input.status,
        fromDate: input.fromDate,
        toDate: input.toDate,
        sorting: input.sorting,
        skipCount: input.skipCount,
        maxResultCount: input.maxResultCount,
      },
    },
      { apiName: this.apiName,...config });
  

  
  getNextPriority = (companyId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, number>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/bank-transaction-rule/next-priority/${companyId}`,
    },
      { apiName: this.apiName,...config });
  

  
  reorderPriorities = (companyId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: `/api/app/bank-transaction-rule/reorder-priorities/${companyId}`,
    },
      { apiName: this.apiName,...config });
}
