import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockProjectedQtyComponent } from './stock-projected-qty.component';
import { StockProjectedQtyService } from '../../../proxy/inventory/stock-projected-qty.service';
import { ItemService } from '../../../proxy/inventory/item.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('StockProjectedQtyComponent', () => {
  it('surfaces backend error via ToasterService when loadData fails', () => {
    const reportServiceMock = {
      getReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Projected qty query failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: StockProjectedQtyService, useValue: reportServiceMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockProjectedQtyComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(comp.data()).toBeNull();
    expect(toasterMock.error).toHaveBeenCalledWith('Projected qty query failed');
  });

  it('scopes warehouses to non-group entries of the active company', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-c1-leaf', name: 'Main - C1', companyId: 'comp-1', isGroup: false },
          { id: 'wh-c1-group', name: 'All - C1', companyId: 'comp-1', isGroup: true },
          { id: 'wh-c2-leaf', name: 'Main - C2', companyId: 'comp-2', isGroup: false },
        ],
      })),
    };

    const injector = Injector.create({
      providers: [
        { provide: StockProjectedQtyService, useValue: { getReport: vi.fn().mockReturnValue(of({ rows: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockProjectedQtyComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c1-leaf']);
  });
});
