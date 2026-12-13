import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SerialNoListComponent } from './serial-no-list.component';
import { SerialNoService } from '../../proxy/inventory/serial-no.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SerialNoListComponent', () => {
  it('scopes warehouse lookup to active company on init', () => {
    const warehouseMock = { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main Store' }] })) };
    const injector = Injector.create({
      providers: [
        { provide: SerialNoService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SerialNoListComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouseNames()['wh-1']).toBe('Main Store');
  });
});
