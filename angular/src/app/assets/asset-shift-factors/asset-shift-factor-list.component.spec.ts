import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { AssetShiftFactorListComponent } from './asset-shift-factor-list.component';
import { AssetShiftFactorService } from '../../proxy/assets/asset-shift-factor.service';

describe('AssetShiftFactorListComponent', () => {
  it('paginates with skipCount and surfaces load errors', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 25 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Shift factor load failed' } } }))),
      delete: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: AssetShiftFactorService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetShiftFactorListComponent());
    comp.ngOnInit();
    expect(comp.totalCount()).toBe(25);
    expect(service.getList).toHaveBeenCalledWith({ skipCount: 0, maxResultCount: 20 });

    comp.onPageChange({ pageIndex: 1, pageSize: 20 });
    expect(service.getList).toHaveBeenLastCalledWith({ skipCount: 20, maxResultCount: 20 });
    expect(toaster.error).toHaveBeenCalledWith('Shift factor load failed');
  });
});
