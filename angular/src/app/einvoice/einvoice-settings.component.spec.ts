import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EInvoiceSettingsComponent } from './einvoice-settings.component';
import { EInvoiceSettingsService } from '../proxy/einvoice/einvoice-settings.service';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';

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

    comp.tinIdValue = '';
    comp.tinTaxpayerName = ' Acme Sdn Bhd ';
    comp.lookupTin();
    expect(settingsService.searchTaxpayer).toHaveBeenCalledWith(undefined, undefined, 'Acme Sdn Bhd');
  });

  it('validates TIN + ID pair via EInvoiceService.validateTaxpayerTin', () => {
    const eInvoiceApi = {
      validateTaxpayerTin: vi.fn().mockReturnValue(of({ isValid: true, statusCode: 200, tin: 'C1234567890' })),
    };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceSettingsService, useValue: { getConnectionStatus: vi.fn().mockReturnValue(of({})) } },
        { provide: EInvoiceService, useValue: eInvoiceApi },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceSettingsComponent());
    comp.validateTinValue = ' C1234567890 ';
    comp.validateIdType = 'BRN';
    comp.validateIdValue = ' 202001001234 ';
    comp.validateTaxpayerTin();

    expect(eInvoiceApi.validateTaxpayerTin).toHaveBeenCalledWith({
      tin: 'C1234567890',
      idType: 'BRN',
      idValue: '202001001234',
    });
    expect(comp.tinValidationResult()?.isValid).toBe(true);
    expect(comp.tinValidating()).toBe(false);
  });

  it('flags missing certificate only when documentVersion is 1.1 and no certificate is configured', () => {
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceSettingsService, useValue: { getConnectionStatus: vi.fn().mockReturnValue(of({})) } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceSettingsComponent());
    comp.status.set({ isConfigured: true, isConnected: false, isCertificateConfigured: false, documentVersion: '1.0' } as any);
    comp.credForm.patchValue({ documentVersion: '1.0' });
    expect(comp.isMissingCertificateForSignedVersion()).toBe(false);

    comp.credForm.patchValue({ documentVersion: '1.1' });
    expect(comp.isMissingCertificateForSignedVersion()).toBe(true);

    comp.status.set({ isConfigured: true, isConnected: false, isCertificateConfigured: true, documentVersion: '1.1' } as any);
    expect(comp.isMissingCertificateForSignedVersion()).toBe(false);
  });
});
