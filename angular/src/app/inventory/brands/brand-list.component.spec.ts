import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BrandListComponent } from './brand-list.component';
import { BrandService } from '../../proxy/inventory/brand.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BrandListComponent', () => {
  it('passes active companyId to warehouse and account queries on init', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main', companyId: 'comp-1', isGroup: false }] })),
    };
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'acc-1', accountName: 'Sales', companyId: 'comp-1', isGroup: false }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: BrandService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: AccountService, useValue: accountMock },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BrandListComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
  });

  it('surfaces nested ABP error detail when deleteBrand fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: BrandService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })), delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Brand is linked to active items' } } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BrandListComponent());
    comp.deleteBrand('brand-1');

    expect(toaster.error).toHaveBeenCalledWith('Brand is linked to active items');
  });
});
