import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AvailableStockForPackingItemsComponent } from './available-stock-for-packing-items.component';
import { SalesAnalyticsService } from '../../../proxy/sales/sales-analytics.service';
import { ProductBundleService } from '../../../proxy/sales/product-bundle.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('AvailableStockForPackingItemsComponent', () => {
  it('passes selected companyId when loading warehouse filter options', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main Store' }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: SalesAnalyticsService, useValue: { getAvailableStockForPackingItemsReport: vi.fn().mockReturnValue(of([])) } },
        { provide: ProductBundleService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AvailableStockForPackingItemsComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-1']);
  });
});
