import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProductBundleFormComponent } from './product-bundle-form.component';
import { ProductBundleService } from '../../proxy/sales/product-bundle.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ProductBundleFormComponent', () => {
  it('filters stock and fixed-asset items out of parent options and blocks self-reference on save', () => {
    const pbMock = { create: vi.fn().mockReturnValue(of({ id: 'pb-1' })) };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ProductBundleService, useValue: pbMock },
        { provide: ToasterService, useValue: toasterMock },
        {
          provide: ItemService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'kit-1', itemCode: 'KIT', itemName: 'Kit', maintainStock: false, isFixedAsset: false },
                { id: 'stk-1', itemCode: 'STK', itemName: 'Stock', maintainStock: true, isFixedAsset: false },
                { id: 'ast-1', itemCode: 'AST', itemName: 'Asset', maintainStock: false, isFixedAsset: true },
              ],
            })),
          },
        },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProductBundleFormComponent());
    comp.ngOnInit();

    expect(comp.parentItemOptions.map((i: any) => i.id)).toEqual(['kit-1']);

    comp.form.patchValue({ parentItemId: 'kit-1' });
    expect(comp.componentItemOptions.map((i: any) => i.id)).toEqual(['stk-1', 'ast-1']);

    comp.componentsArray.at(0).patchValue({ itemId: 'kit-1', quantity: 1 });
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(pbMock.create).not.toHaveBeenCalled();
  });
});
