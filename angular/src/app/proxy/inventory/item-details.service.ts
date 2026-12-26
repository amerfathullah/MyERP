import type { GetItemDetailsInput, ItemDetailsDto } from './models';
import { RestService, Rest } from '@abp/ng.core';
import { Injectable, inject } from '@angular/core';

@Injectable({
  providedIn: 'root',
})
export class ItemDetailsService {
  private restService = inject(RestService);
  apiName = 'Default';
  

  
  getItemDetails = (input: GetItemDetailsInput, config?: Partial<Rest.Config>) =>
    this.restService.request<any, ItemDetailsDto>({
      method: 'GET',
      headers: { Accept: 'application/json' },
      url: '/api/app/item-details/item-details',
      params: { itemId: input.itemId, transactionType: input.transactionType, warehouseId: input.warehouseId, companyId: input.companyId, supplierId: input.supplierId, customerId: input.customerId, priceListId: input.priceListId, transactionDate: input.transactionDate, leadId: input.leadId, prospectId: input.prospectId, currencyCode: input.currencyCode, exchangeRate: input.exchangeRate, fromWarehouseId: input.fromWarehouseId, isMaterialRequest: input.isMaterialRequest, isMaterialTransfer: input.isMaterialTransfer },
    },
      { apiName: this.apiName,...config });
}
