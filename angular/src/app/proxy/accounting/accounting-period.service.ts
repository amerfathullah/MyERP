import type { AccountingPeriodDto } from './models';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class AccountingPeriodService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  close = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, AccountingPeriodDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/accounting-period/${id}/close`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<AccountingPeriodDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/accounting-period',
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
