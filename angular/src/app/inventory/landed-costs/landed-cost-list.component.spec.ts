import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LandedCostListComponent } from './landed-cost-list.component';
import { LandedCostVoucherService } from '../../proxy/inventory/landed-cost-voucher.service';

describe('LandedCostListComponent', () => {
  it('surfaces toaster error and clears loading when fetching landed cost vouchers fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: LandedCostVoucherService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'LCV load failed' } } }))) } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LandedCostListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('LCV load failed');
  });
});
