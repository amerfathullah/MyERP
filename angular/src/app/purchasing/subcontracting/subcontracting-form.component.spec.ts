import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { SubcontractingFormComponent } from './subcontracting-form.component';
import { SubcontractingService } from '../../proxy/purchasing/subcontracting.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SubcontractingFormComponent', () => {
  it('loads Purchase Orders for picker and submits selected purchaseOrderId', () => {
    const createOrderSpy = vi.fn().mockReturnValue(of({ id: 'sco-1' }));
    const navigateSpy = vi.fn();
    const poListSpy = vi.fn().mockReturnValue(of({
      items: [{ id: 'po-1', orderNumber: 'PO-0001', supplierName: 'Acme Metals' }],
    }));

    const injector = Injector.create({
      providers: [
        { provide: SubcontractingService, useValue: { createOrder: createOrderSpy } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'sup-1', name: 'Acme Metals' }] })) } },
        { provide: PurchaseOrderService, useValue: { getList: poListSpy } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'it-1', itemCode: 'FG-01', itemName: 'Widget' }] })) } },
        { provide: ManufacturingService, useValue: { getBomItemsForSubcontracting: vi.fn().mockReturnValue(of(null)) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: Router, useValue: { navigate: navigateSpy } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingFormComponent());
    comp.ngOnInit();

    expect(poListSpy).toHaveBeenCalledWith({ skipCount: 0, maxResultCount: 200, companyId: 'comp-1', sorting: '' });
    expect(comp.purchaseOrders().map(p => p.orderNumber)).toEqual(['PO-0001']);

    comp.form.supplierId = 'sup-1';
    comp.form.purchaseOrderId = 'po-1';
    comp.form.items[0].itemId = 'it-1';
    comp.form.items[0].qty = 5;
    comp.form.items[0].rate = 100;
    comp.save();

    expect(createOrderSpy).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      supplierId: 'sup-1',
      purchaseOrderId: 'po-1',
    }));
    expect(navigateSpy).toHaveBeenCalledWith(['/purchasing/subcontracting', 'sco-1']);
  });
});
