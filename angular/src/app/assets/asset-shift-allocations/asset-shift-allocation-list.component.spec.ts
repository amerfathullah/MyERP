import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetShiftAllocationListComponent } from './asset-shift-allocation-list.component';
import { AssetShiftAllocationService } from '../../proxy/assets/asset-shift-allocation.service';

describe('AssetShiftAllocationListComponent', () => {
  it('surfaces toaster error and resets isLoading when loadData fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Shift allocations failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: AssetShiftAllocationService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetShiftAllocationListComponent());
    comp.loadData();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Shift allocations failed');
  });
});
