import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { MonthlyDistributionListComponent } from './monthly-distribution-list.component';
import { MonthlyDistributionService } from '../../proxy/accounting/monthly-distribution.service';

describe('MonthlyDistributionListComponent', () => {
  it('surfaces error toast when loading monthly distributions fails', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Distribution load failed' } } })),
      ),
      delete: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: MonthlyDistributionService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MonthlyDistributionListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Distribution load failed');
  });
});
