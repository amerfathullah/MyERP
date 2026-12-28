import type { CreatePaymentRequestDto, PaymentRequestDto, PaymentRequestPaymentDto, PaymentRequestReferenceDefaultsDto, PaymentRequestSubscriptionPlanDto, PaymentRequestSummaryDto, ResendPaymentEmailResultDto, UpdatePaymentRequestDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';
import type { CompanyFilteredPagedRequestDto } from '../shared/models';

@Injectable({
  providedIn: 'root',
})
export class PaymentRequestService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  cancel = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}/cancel`,
    },
      { apiName: this.apiName,...config });
  

  
  create = (input: CreatePaymentRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/payment-request',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/payment-request/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: CompanyFilteredPagedRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<PaymentRequestDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/payment-request',
      params: { companyId: input.companyId, filter: input.filter, status: input.status, fromDate: input.fromDate, toDate: input.toDate, sorting: input.sorting, skipCount: input.skipCount, maxResultCount: input.maxResultCount },
    },
      { apiName: this.apiName,...config });
  

  
  getPayments = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestPaymentDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}/payments`,
    },
      { apiName: this.apiName,...config });
  

  
  getReferenceDefaults = (referenceDoctype: string, referenceId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestReferenceDefaultsDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/reference-defaults/${referenceId}`,
      params: { referenceDoctype },
    },
      { apiName: this.apiName,...config });
  

  
  getSubscriptionDetails = (referenceDoctype: string, referenceId: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestSubscriptionPlanDto[]>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/subscription-details/${referenceId}`,
      params: { referenceDoctype },
    },
      { apiName: this.apiName,...config });
  

  
  getSummary = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestSummaryDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}/summary`,
    },
      { apiName: this.apiName,...config });
  

  
  markFailed = (id: string, reason?: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}/mark-failed`,
      params: { reason },
    },
      { apiName: this.apiName,...config });
  

  
  pay = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}/pay`,
    },
      { apiName: this.apiName,...config });
  

  
  resendPaymentEmail = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ResendPaymentEmailResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}/resend-payment-email`,
    },
      { apiName: this.apiName,...config });
  

  
  retry = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}/retry`,
    },
      { apiName: this.apiName,...config });
  

  
  submit = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}/submit`,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: UpdatePaymentRequestDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PaymentRequestDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/payment-request/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
}
