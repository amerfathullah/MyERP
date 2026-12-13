import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ItemVariantDetailsComponent } from './item-variant-details.component';
import { ItemVariantDetailsService } from '../../../proxy/inventory/item-variant-details.service';
import { ItemService } from '../../../proxy/inventory/item.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('ItemVariantDetailsComponent', () => {
  it('surfaces toaster errors when dropdown or report calls fail', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ItemVariantDetailsService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Variant report failed' } } }))) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Templates failed' } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Warehouses failed' } } }))) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemVariantDetailsComponent());
    comp.ngOnInit();
    comp.selectedTemplateItemId = 'tpl-1';
    comp.loadData();

    expect(toaster.error).toHaveBeenCalledWith('Templates failed');
    expect(toaster.error).toHaveBeenCalledWith('Warehouses failed');
    expect(toaster.error).toHaveBeenCalledWith('Variant report failed');
    expect(comp.isLoading()).toBe(false);
  });

  it('scopes active non-group warehouses to the active company', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-c1-leaf', name: 'Main - C1', companyId: 'co-1', isGroup: false, isActive: true },
          { id: 'wh-c1-group', name: 'All - C1', companyId: 'co-1', isGroup: true, isActive: true },
          { id: 'wh-c2-leaf', name: 'Main - C2', companyId: 'co-2', isGroup: false, isActive: true },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: ItemVariantDetailsService, useValue: { getReport: vi.fn().mockReturnValue(of({ rows: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemVariantDetailsComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c1-leaf']);
  });
});
