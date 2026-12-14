import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { of } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { filterBundlesBySearch, SerialAndBatchBundleListComponent } from './serial-and-batch-bundle-list.component';
import { SerialAndBatchBundleService } from '../../proxy/inventory/serial-and-batch-bundle.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { SerialAndBatchBundleDto } from '../../proxy/inventory/models';

describe('SerialAndBatchBundleListComponent', () => {
  const sampleBundles: SerialAndBatchBundleDto[] = [
    {
      id: 'b-1',
      itemName: 'Industrial Pump X1',
      bundleType: 'Inward',
      voucherType: 'Purchase Receipt',
      totalQty: 5,
      entryCount: 5,
      isCancelled: false,
    },
    {
      id: 'b-2',
      itemName: 'Valve Kit',
      bundleType: 'Outward',
      voucherType: 'Delivery Note',
      totalQty: 2,
      entryCount: 2,
      isCancelled: false,
    },
  ];

  it('filters bundles by item name, voucher type, or bundle type', () => {
    expect(filterBundlesBySearch(sampleBundles, '')).toHaveLength(2);
    expect(filterBundlesBySearch(sampleBundles, 'pump')).toHaveLength(1);
    expect(filterBundlesBySearch(sampleBundles, 'delivery note')[0].id).toBe('b-2');
  });

  it('scopes filter warehouses to selected company, excludes group warehouses, and clears warehouseId on company switch', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-c1', name: 'Co1 WH', companyId: 'co-1', isGroup: false },
          { id: 'wh-c1-grp', name: 'Co1 Group WH', companyId: 'co-1', isGroup: true },
          { id: 'wh-c2', name: 'Co2 WH', companyId: 'co-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: SerialAndBatchBundleService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'co-1' }, { id: 'co-2' }] })) } },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SerialAndBatchBundleListComponent());
    comp.ngOnInit();
    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c1']);

    comp.warehouseId = 'wh-c1';
    comp.companyId = 'co-2';
    comp.onCompanyChange();
    expect(warehouseMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'co-2' }));
    expect(comp.warehouseId).toBe('');
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c2']);
  });
});
