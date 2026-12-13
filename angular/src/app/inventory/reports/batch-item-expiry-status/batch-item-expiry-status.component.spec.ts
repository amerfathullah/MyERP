import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BatchItemExpiryStatusComponent } from './batch-item-expiry-status.component';
import { BatchItemExpiryStatusService } from '../../../proxy/inventory/batch-item-expiry-status.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { ItemService } from '../../../proxy/inventory/item.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('BatchItemExpiryStatusComponent', () => {
  it('scopes warehouses to non-group entries of the active company', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-c1-leaf', name: 'Main - C1', companyId: 'co-1', isGroup: false },
          { id: 'wh-c1-group', name: 'All - C1', companyId: 'co-1', isGroup: true },
          { id: 'wh-c2-leaf', name: 'Main - C2', companyId: 'co-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: BatchItemExpiryStatusService, useValue: { getReport: vi.fn().mockReturnValue(of({ rows: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BatchItemExpiryStatusComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c1-leaf']);
  });
});
