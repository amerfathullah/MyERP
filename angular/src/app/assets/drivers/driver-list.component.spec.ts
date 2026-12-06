import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DriverListComponent } from './driver-list.component';
import { DriverService } from '../../proxy/assets/driver.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('DriverListComponent', () => {
  it('surfaces toaster errors on load, suspend, reinstate, markLeft, and delete failures', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load drivers failed' } } }))),
      suspend: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Suspend failed' } } }))),
      reinstate: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Reinstate failed' } } }))),
      markLeft: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'MarkLeft failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Delete driver failed' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: DriverService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DriverListComponent());
    comp.loadData();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load drivers failed');

    comp.suspend({ id: 'd-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Suspend failed');

    comp.reinstate({ id: 'd-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Reinstate failed');

    comp.markLeft({ id: 'd-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('MarkLeft failed');

    comp.delete({ id: 'd-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Delete driver failed');
  });
});
