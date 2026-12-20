import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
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

  it('surfaces nested ABP data.detail and data.reason errors on load and delete failure', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { detail: 'Fiscal year closed' }, message: 'Generic error' } } })),
      ),
      delete: vi.fn().mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { reason: 'Distribution linked to active budgets' }, message: 'Delete failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: MonthlyDistributionService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MonthlyDistributionListComponent());
    comp.ngOnInit();
    comp.remove({ id: 'md-1' } as any);

    expect(toaster.error).toHaveBeenCalledWith('Fiscal year closed');
    expect(toaster.error).toHaveBeenCalledWith('Distribution linked to active budgets');
  });
});
