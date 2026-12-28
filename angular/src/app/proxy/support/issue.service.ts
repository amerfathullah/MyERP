import type { CreateIssueDto, GetIssueListDto, IssueDto, ResetIssueSlaDto, ResolveIssueDto, SplitIssueDto, UpdateIssueDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class IssueService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateIssueDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/issue',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/issue/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: GetIssueListDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<IssueDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/issue',
      params: { status: input.status, companyId: input.companyId, filter: input.filter, priority: input.priority, customerId: input.customerId, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  hold = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}/hold`,
    },
      { apiName: this.apiName,...config });
  

  
  reopen = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}/reopen`,
    },
      { apiName: this.apiName,...config });
  

  
  reply = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}/reply`,
    },
      { apiName: this.apiName,...config });
  

  
  resetSla = (id: string, input: ResetIssueSlaDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}/reset-sla`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  resolve = (id: string, input: ResolveIssueDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}/resolve`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  split = (id: string, input: SplitIssueDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}/split`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: UpdateIssueDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, IssueDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/issue/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
