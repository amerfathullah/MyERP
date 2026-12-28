import type {
  CreateWarrantyClaimDto,
  GetWarrantyClaimListDto,
  UpdateWarrantyClaimDto,
  WarrantyClaimDto,
  WarrantyClaimSerialDefaultsDto,
} from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class WarrantyClaimService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: `/api/app/warranty-claim/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  close = (id: string, resolution: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: `/api/app/warranty-claim/${id}/close`,
      params: { resolution },
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateWarrantyClaimDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, WarrantyClaimDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/warranty-claim',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  createMaintenanceVisit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, string>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/warranty-claim/${id}/maintenance-visit`,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/warranty-claim/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, WarrantyClaimDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/warranty-claim/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: GetWarrantyClaimListDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<WarrantyClaimDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/warranty-claim',
      params: { filter: input.filter, companyId: input.companyId, status: input.status, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getSerialNoDefaults = (serialNoId: string, customerId?: string, complaintDate?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, WarrantyClaimSerialDefaultsDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/warranty-claim/serial-no-defaults/${serialNoId}`,
      params: { customerId, complaintDate },
    },
      { apiName: this.apiName,...config });
  

  
  reopen = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: `/api/app/warranty-claim/${id}/reopen`,
    },
      { apiName: this.apiName,...config });
  

  
  startWork = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: `/api/app/warranty-claim/${id}/start-work`,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: UpdateWarrantyClaimDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, WarrantyClaimDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/warranty-claim/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
