import type { CalculateDiscountingDto, CreateInvoiceDiscountingDto, DisburseInvoiceDiscountingDto, DiscountingCalculationResultDto, InvoiceDiscountingDto, InvoiceForDiscountingDto, SubmitInvoiceDiscountingDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedAndSortedResultRequestDto, PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class InvoiceDiscountingService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  calculate = (input: CalculateDiscountingDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, DiscountingCalculationResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/invoice-discounting/calculate',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, InvoiceDiscountingDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/invoice-discounting/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreateInvoiceDiscountingDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, InvoiceDiscountingDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/invoice-discounting',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/invoice-discounting/${id}`,
    },
      { apiName: this.apiName,...config });


  disburse = (id: string, input: DisburseInvoiceDiscountingDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, InvoiceDiscountingDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/invoice-discounting/${id}/disburse`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, InvoiceDiscountingDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/invoice-discounting/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getEligibleInvoices = (
    companyId: string,
    customerId?: string,
    fromDate?: string,
    toDate?: string,
    minAmount?: number,
    maxAmount?: number,
    config?: Partial<Rest.Config>,
  ) =>
    this.restService.request<any, InvoiceForDiscountingDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/invoice-discounting/eligible-invoices',
      params: { companyId, customerId, fromDate, toDate, minAmount, maxAmount },
    },
      { apiName: this.apiName,...config });


  getPartyAccountForSalesInvoice = (salesInvoiceId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, string | null>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/invoice-discounting/party-account-for-sales-invoice/${salesInvoiceId}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: PagedAndSortedResultRequestDto, companyId?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<InvoiceDiscountingDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/invoice-discounting',
      params: { sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount, companyId },
    },
      { apiName: this.apiName,...config });
  

  
  settle = (id: string, settlementDate?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, InvoiceDiscountingDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/invoice-discounting/${id}/settle`,
      params: { settlementDate },
    },
      { apiName: this.apiName,...config });


  submit = (id: string, input: SubmitInvoiceDiscountingDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, InvoiceDiscountingDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/invoice-discounting/${id}/submit`,
      body: input,
    },
      { apiName: this.apiName,...config });


  update = (id: string, input: CreateInvoiceDiscountingDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, InvoiceDiscountingDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/invoice-discounting/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
