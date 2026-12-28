import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PartySpecificItemListComponent } from './party-specific-item-list.component';
import { PartySpecificItemService } from '../../proxy/sales/party-specific-item.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { HierarchyMasterDataService } from '../../proxy/core/hierarchy-master-data.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { ItemGroupService } from '../../proxy/inventory/item-group.service';
import { BrandService } from '../../proxy/inventory/brand.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PartySpecificItemListComponent', () => {
  it('surfaces error toast and clears loading when loadRules fails', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: PartySpecificItemService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Rules fetch failed' } } }))) } },
        { provide: CustomerService, useValue: { getList: vi.fn() } },
        { provide: SupplierService, useValue: { getList: vi.fn() } },
        { provide: HierarchyMasterDataService, useValue: { getCustomerGroups: vi.fn(), getSupplierGroups: vi.fn() } },
        { provide: ItemService, useValue: { getList: vi.fn() } },
        { provide: ItemGroupService, useValue: { getList: vi.fn() } },
        { provide: BrandService, useValue: { getList: vi.fn() } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PartySpecificItemListComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Rules fetch failed');
  });
});
