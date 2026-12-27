import type {
  CouponCodeDto,
  CouponValidationResultDto,
  CreateCouponCodeDto,
  GetCouponCodeListDto,
  UpdateCouponCodeDto,
} from './models';
import { RestService, Rest } from '@abp/ng.core';
import type { PagedResultDto } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class CouponCodeService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  create = (input: CreateCouponCodeDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, CouponCodeDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/coupon-code',
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  delete = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'DELETE',
      url: `/api/app/coupon-code/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  get = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, CouponCodeDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: `/api/app/coupon-code/${id}`,
    },
      { apiName: this.apiName,...config });
  

  
  getList = (input: GetCouponCodeListDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, PagedResultDto<CouponCodeDto>>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/coupon-code',
      params: {
        companyId: input.companyId,
        filter: input.filter,
        couponType: input.couponType,
        isEnabled: input.isEnabled,
        sorting: input.sorting,
        skipCount: input.skipCount,
        maxResultCount: input.maxResultCount,
      },
    },
      { apiName: this.apiName,...config });
  

  
  reverseUsage = (couponCode: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: '/api/app/coupon-code/reverse-usage',
      params: { couponCode },
    },
      { apiName: this.apiName,...config });
  

  
  toggle = (id: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, void>({
      method: 'POST',
      url: `/api/app/coupon-code/${id}/toggle`,
    },
      { apiName: this.apiName,...config });
  

  
  update = (id: string, input: UpdateCouponCodeDto, config?: Partial<Rest.Config>) =>
    this.restService.request<any, CouponCodeDto>({
      method: 'PUT',
      headers: { Accept: 'application/json' },
      url: `/api/app/coupon-code/${id}`,
      body: input,
    },
      { apiName: this.apiName,...config });
  

  
  validateAndApply = (couponCode: string, customerId: string, transactionDate: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, string>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: `/api/app/coupon-code/validate-and-apply/${customerId}`,
      params: { couponCode, transactionDate },
    },
      { apiName: this.apiName,...config });
  

  
  validatePreview = (couponCode: string, customerId: string | undefined, transactionDate: string, config?: Partial<Rest.Config>) =>
    this.restService.request<any, CouponValidationResultDto>({
      method: 'POST',
      headers: { Accept: 'application/json' },
      url: '/api/app/coupon-code/validate-preview',
      params: { couponCode, customerId, transactionDate },
    },
      { apiName: this.apiName,...config });
}
