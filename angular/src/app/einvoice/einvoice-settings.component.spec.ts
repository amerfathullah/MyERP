import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EInvoiceSettingsComponent } from './einvoice-settings.component';
import { EInvoiceSettingsService } from '../proxy/einvoice/einvoice-settings.service';

describe('EInvoiceSettingsComponent', () => {
  it('surfaces toaster error and resets statusLoading when loadStatus fails', () => {
    const settingsService = {
      getConnectionStatus: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'LHDN status failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: EInvoiceSettingsService, useValue: settingsService },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceSettingsComponent());
    comp.loadStatus();

    expect(comp.statusLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('LHDN status failed');
  });
});
