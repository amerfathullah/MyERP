import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PurchaseOrderListComponent } from './purchase-order-list.component';
import { PurchaseOrderStore } from '../store/purchase-order.store';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { PurchaseConversionService } from '../../proxy/purchasing/purchase-conversion.service';

describe('PurchaseOrderListComponent', () => {
  it('surfaces toaster error and clears isBulkProcessing when bulkSubmit fails', () => {
    const poService = {
      bulkSubmit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Budget exceeded' } } }))),
    };
    const toaster = { success: vi.fn(), warn: vi.fn(), info: vi.fn(), error: vi.fn() };
    const store = {
      entities: () => [{ id: 'po-1', status: 'Draft' }],
      load: vi.fn(),
    };

    const injector = Injector.create({
      providers: [
        { provide: PurchaseOrderStore, useValue: store },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: PurchaseOrderService, useValue: poService },
        { provide: PurchaseConversionService, useValue: {} },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PurchaseOrderListComponent());
    comp.toggleSelect('po-1', true);
    comp.bulkSubmit();

    expect(comp.isBulkProcessing).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Budget exceeded');
  });

  it('applies status query param before initial loadData', () => {
    const store = { entities: () => [], load: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: PurchaseOrderStore, useValue: store },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: { status: 'ToDeliverAndBill' } } } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: PurchaseOrderService, useValue: {} },
        { provide: PurchaseConversionService, useValue: {} },
        { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), info: vi.fn(), error: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PurchaseOrderListComponent());
    comp.ngOnInit();

    expect(comp.statusFilter).toBe('ToDeliverAndBill');
    expect(store.load).toHaveBeenCalledWith(expect.objectContaining({ status: 'ToDeliverAndBill' }));
  });
});
