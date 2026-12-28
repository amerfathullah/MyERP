import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SubscriptionSettingsComponent } from './subscription-settings.component';
import { SubscriptionSettingsService } from '../../proxy/accounting/subscription-settings.service';

describe('SubscriptionSettingsComponent', () => {
  it('surfaces load errors and blocks negative gracePeriod before saving', () => {
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Settings load failed' } } }))),
      update: vi.fn().mockReturnValue(of({})),
    };
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: SubscriptionSettingsService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubscriptionSettingsComponent());
    comp.ngOnInit();
    expect(toaster.error).toHaveBeenCalledWith('Settings load failed');

    comp.form.patchValue({ gracePeriod: -2 });
    comp.save();
    expect(service.update).not.toHaveBeenCalled();

    comp.form.patchValue({ gracePeriod: 3 });
    comp.save();
    expect(service.update).toHaveBeenCalledWith(expect.objectContaining({ gracePeriod: 3 }));
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullySaved');
  });
});
