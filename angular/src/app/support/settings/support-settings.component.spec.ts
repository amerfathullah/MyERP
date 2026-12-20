import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SupportSettingsComponent } from './support-settings.component';
import { SupportSettingsService } from '../../proxy/support/support-settings.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SupportSettingsComponent', () => {
  it('surfaces error toast when loading company support settings fails', () => {
    const serviceMock = {
      getForCompany: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Settings unavailable' } } }))),
      save: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: SupportSettingsService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupportSettingsComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Settings unavailable');
  });

  it('prefers nested ABP data.reason over generic message when loading fails', () => {
    const serviceMock = {
      getForCompany: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { reason: 'Company disabled' }, message: 'Failed' } } }))
      ),
      save: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: SupportSettingsService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupportSettingsComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Company disabled');
  });
});
