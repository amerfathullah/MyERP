import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ExponentialSmoothingForecastingComponent } from './exponential-smoothing-forecasting.component';
import { ExponentialSmoothingForecastingService } from '../../proxy/manufacturing/exponential-smoothing-forecasting.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ExponentialSmoothingForecastingComponent', () => {
  it('passes selected companyId when loading warehouse filter options', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'FG Store' }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: ExponentialSmoothingForecastingService, useValue: { getForecast: vi.fn().mockReturnValue(of(null)) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ExponentialSmoothingForecastingComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-1']);
  });
});
