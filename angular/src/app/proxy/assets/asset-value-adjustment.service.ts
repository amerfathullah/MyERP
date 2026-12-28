import type { AssetCurrentValueDto, AssetValueAdjustmentDto, CreateUpdateAssetValueAdjustmentDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';

@Injectable({
  providedIn: 'root',
})
export class AssetValueAdjustmentService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetValueAdjustmentDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/asset-value-adjustment/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateUpdateAssetValueAdjustmentDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetValueAdjustmentDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/asset-value-adjustment',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/asset-value-adjustment/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetValueAdjustmentDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/asset-value-adjustment/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getCurrentValue = (assetId: string, date: string, financeBookId?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetCurrentValueDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/asset-value-adjustment/current-value',
      params: { assetId, date, financeBookId },
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<AssetValueAdjustmentDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/asset-value-adjustment',
      params: { companyId: input.companyId, filter: input.filter, status: input.status, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  submit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetValueAdjustmentDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/asset-value-adjustment/${id}/submit`,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: CreateUpdateAssetValueAdjustmentDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetValueAdjustmentDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/asset-value-adjustment/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
