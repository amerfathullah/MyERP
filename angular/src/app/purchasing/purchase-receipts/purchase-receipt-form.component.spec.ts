import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PurchaseReceiptFormComponent } from './purchase-receipt-form.component';
import { PurchaseReceiptService } from '../../proxy/purchasing/purchase-receipt.service';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PurchaseReceiptFormComponent', () => {
  it('passes companyId to warehouseService.getList on init and reloads on company change', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main', companyId: 'comp-1', isGroup: false }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
        { provide: PurchaseReceiptService, useValue: { get: vi.fn() } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn(), info: vi.fn() } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: PurchaseOrderService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PurchaseReceiptFormComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));

    comp.form.patchValue({ companyId: 'comp-2' });
    expect(warehouseMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
  });
});
