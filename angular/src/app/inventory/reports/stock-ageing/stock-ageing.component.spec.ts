import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockAgeingComponent } from './stock-ageing.component';
import { StockAgeingService } from '../../../proxy/inventory/stock-ageing.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { ItemGroupService } from '../../../proxy/inventory/item-group.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('StockAgeingComponent', () => {
  it('surfaces toaster error and clears loading when stock ageing report fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: StockAgeingService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Stock ageing failed' } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemGroupService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockAgeingComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Stock ageing failed');
  });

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
        { provide: StockAgeingService, useValue: { getReport: vi.fn().mockReturnValue(of({ rows: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: ItemGroupService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockAgeingComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c1-leaf']);
  });
});
