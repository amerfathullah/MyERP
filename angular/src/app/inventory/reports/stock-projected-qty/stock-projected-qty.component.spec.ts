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
});
