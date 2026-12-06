import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ItemVariantDetailsComponent } from './item-variant-details.component';
import { ItemVariantDetailsService } from '../../../proxy/inventory/item-variant-details.service';
import { ItemService } from '../../../proxy/inventory/item.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';

describe('ItemVariantDetailsComponent', () => {
  it('surfaces toaster errors when dropdown or report calls fail', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ItemVariantDetailsService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Variant report failed' } } }))) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Templates failed' } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Warehouses failed' } } }))) } },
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
});
