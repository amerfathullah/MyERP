import type { AssetCapitalizationDto, CreateUpdateAssetCapitalizationDto } from './models';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class AssetCapitalizationService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetCapitalizationDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/asset-capitalization/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateUpdateAssetCapitalizationDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetCapitalizationDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/asset-capitalization',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/asset-capitalization/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetCapitalizationDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/asset-capitalization/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<AssetCapitalizationDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/asset-capitalization',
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
  

  
  submit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetCapitalizationDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/asset-capitalization/${id}/submit`,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: CreateUpdateAssetCapitalizationDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AssetCapitalizationDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/asset-capitalization/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
