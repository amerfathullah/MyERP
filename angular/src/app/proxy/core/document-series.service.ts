import type { CreateDocumentSeriesDto, DocumentSeriesDto } from './models';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class DocumentSeriesService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  create = (input: CreateDocumentSeriesDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, DocumentSeriesDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/document-series',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<DocumentSeriesDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/document-series',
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
