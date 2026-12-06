import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AppointmentBookingSettingsComponent } from './appointment-booking-settings.component';
import { AppointmentBookingSettingsService } from '../../proxy/crm/appointment-booking-settings.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AppointmentBookingSettingsComponent', () => {
  it('shows error toast when loading settings fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getForCompany: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Settings load failed' } } }))),
      save: vi.fn(),
    };
    const companyContext = { currentCompanyId: signal('comp-1') };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: AppointmentBookingSettingsService, useValue: service },
        { provide: CompanyContextService, useValue: companyContext },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new AppointmentBookingSettingsComponent());
    component.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Settings load failed');
  });
});
