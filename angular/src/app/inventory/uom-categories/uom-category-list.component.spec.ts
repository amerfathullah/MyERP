import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { UomCategoryListComponent } from './uom-category-list.component';
import { UomCategoryService } from '../../proxy/inventory/uom-category.service';

describe('UomCategoryListComponent', () => {
  it('surfaces toaster error and clears loading when loading UOM categories fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: UomCategoryService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'UOM categories failed' } } }))) } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new UomCategoryListComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('UOM categories failed');
  });
});
