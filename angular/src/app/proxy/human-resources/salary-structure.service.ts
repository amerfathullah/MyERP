import type { CreateSalaryStructureDto, SalaryStructureDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';

@Injectable({
  providedIn: 'root',
})
export class SalaryStructureService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  create = (input: CreateSalaryStructureDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalaryStructureDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/salary-structure',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalaryStructureDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/salary-structure/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<SalaryStructureDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/salary-structure',
      params: { companyId: input.companyId, filter: input.filter, status: input.status, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: CreateSalaryStructureDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, SalaryStructureDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/salary-structure/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
