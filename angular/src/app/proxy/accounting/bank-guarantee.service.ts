import type { BankGuaranteeDto, BankGuaranteeVoucherDetailsDto, CreateUpdateBankGuaranteeDto, GetBankGuaranteeListInput } from './models';
import type { BankGuaranteeType } from './bank-guarantee-type.enum';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class BankGuaranteeService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BankGuaranteeDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/bank-guarantee/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateUpdateBankGuaranteeDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BankGuaranteeDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/bank-guarantee',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/bank-guarantee/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BankGuaranteeDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/bank-guarantee/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: GetBankGuaranteeListInput, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<BankGuaranteeDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/bank-guarantee',
      params: {
        companyId: input.companyId,
        bgType: input.bgType,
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

  getVoucherDetails = (bgType: BankGuaranteeType, referenceDocId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BankGuaranteeVoucherDetailsDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/bank-guarantee/voucher-details/${referenceDocId}`,
      params: { bgType },
    },
      { apiName: this.apiName,...config });
  

  
  submit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BankGuaranteeDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/bank-guarantee/${id}/submit`,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: CreateUpdateBankGuaranteeDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, BankGuaranteeDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/bank-guarantee/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
