import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AppointmentListComponent } from './appointment-list.component';
import { AppointmentService } from '../../proxy/crm/appointment.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AppointmentListComponent', () => {
  it('surfaces toaster error when loading appointments fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load appointments failed' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: AppointmentService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AppointmentListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Load appointments failed');
  });
});
