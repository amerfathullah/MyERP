import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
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

  it('reloads status and clears clientSecret after saveCredentials, persists documentVersion, and trims TIN lookup', () => {
    const settingsService = {
      getConnectionStatus: vi.fn().mockReturnValue(of({ isConnected: false, environment: 'Production', clientId: 'cid-99', documentVersion: '1.1' })),
      saveCredentials: vi.fn().mockReturnValue(of(void 0)),
      searchTaxpayer: vi.fn().mockReturnValue(of({ isSuccess: true, tin: 'C123' })),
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
    comp.credForm.patchValue({ clientId: ' cid-99 ', clientSecret: 's3cr3t', environment: 'Production', documentVersion: '1.1' });
    comp.saveCredentials();

    expect(settingsService.saveCredentials).toHaveBeenCalledWith({
      clientId: 'cid-99',
      clientSecret: 's3cr3t',
      environment: 'Production',
      documentVersion: '1.1',
    });
    expect(comp.credForm.get('clientSecret')?.value).toBe('');
    expect(comp.credForm.get('documentVersion')?.value).toBe('1.1');
    expect(settingsService.getConnectionStatus).toHaveBeenCalled();

    comp.tinIdType = 'BRN';
    comp.tinIdValue = ' 202001001234 ';
    comp.lookupTin();
    expect(settingsService.searchTaxpayer).toHaveBeenCalledWith('BRN', '202001001234');
  });
});
