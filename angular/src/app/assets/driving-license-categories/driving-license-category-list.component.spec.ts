import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DrivingLicenseCategoryListComponent } from './driving-license-category-list.component';
import { DrivingLicenseCategoryService } from '../../proxy/assets/driving-license-category.service';

describe('DrivingLicenseCategoryListComponent', () => {
  it('surfaces toaster errors when loadData or delete fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load license categories failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'License category in use' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: DrivingLicenseCategoryService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DrivingLicenseCategoryListComponent());
    comp.loadData();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load license categories failed');

    comp.delete({ id: 'lc-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('License category in use');
  });
});
