import type { CreateFiscalYearDto, FiscalYearDto } from './models';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class FiscalYearService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  close = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, FiscalYearDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/fiscal-year/${id}/close`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateFiscalYearDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, FiscalYearDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/fiscal-year',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, FiscalYearDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/fiscal-year/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getCurrent = (companyId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, FiscalYearDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/fiscal-year/current/${companyId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<FiscalYearDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/fiscal-year',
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
}
