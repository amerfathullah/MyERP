import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetCategoryListComponent } from './asset-category-list.component';
import { AssetCategoryService } from '../../proxy/assets/asset-category.service';

describe('AssetCategoryListComponent', () => {
  it('surfaces toaster errors when loadData or delete fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Categories failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Category in use' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: AssetCategoryService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetCategoryListComponent());
    comp.loadData();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Categories failed');

    comp.delete({ id: 'cat-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Category in use');
  });
});
