import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AppointmentDetailComponent } from './appointment-detail.component';
import { AppointmentService } from '../../proxy/crm/appointment.service';

describe('AppointmentDetailComponent', () => {
  it('surfaces toaster error when loading appointment fails', () => {
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Appointment not found' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'appt-1' } } } },
        { provide: AppointmentService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AppointmentDetailComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Appointment not found');
  });
});
