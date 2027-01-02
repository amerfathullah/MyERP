import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EInvoiceSettingsComponent } from './einvoice-settings.component';
import { EInvoiceSettingsService } from '../../proxy/einvoice/einvoice-settings.service';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';

describe('Settings EInvoiceSettingsComponent', () => {
  it('surfaces toaster errors and resets busy flags when actions fail', () => {
    const fail = (message?: string) => throwError(() => (message ? { error: { error: { message } } } : {}));
    const service = {
      getConnectionStatus: vi.fn().mockReturnValue(fail()),
      saveCredentials: vi.fn().mockReturnValue(fail('Invalid secret')),
      connect: vi.fn().mockReturnValue(fail('LHDN unreachable')),
      saveCertificate: vi.fn().mockReturnValue(fail('Bad PFX password')),
      searchTaxpayer: vi.fn().mockReturnValue(fail('TIN API timeout')),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: EInvoiceSettingsService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceSettingsComponent());
    comp.saveCredentials();
    comp.connect();
    comp.uploadCertificate();
    comp.searchTaxpayer();

    expect(comp.isSaving()).toBe(false);
    expect(comp.isConnecting()).toBe(false);
    expect(comp.isUploading()).toBe(false);
    expect(comp.isSearching()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Invalid secret');
    expect(toaster.error).toHaveBeenCalledWith('LHDN unreachable');
    expect(toaster.error).toHaveBeenCalledWith('Bad PFX password');
    expect(toaster.error).toHaveBeenCalledWith('TIN API timeout');
  });

  it('clears clientSecret after saveCredentials, persists documentVersion, trims TIN search input, and prefers ABP detail message', () => {
    const service = {
      getConnectionStatus: vi.fn().mockReturnValue(of({ isConnected: false, environment: 'Production', clientId: 'cid-1', documentVersion: '1.1' })),
      saveCredentials: vi.fn().mockReturnValue(of(void 0)),
      searchTaxpayer: vi.fn().mockReturnValue(throwError(() => ({
        error: { error: { data: { detail: 'LHDN Client ID is required.' }, message: 'Validation failed' } },
      }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: EInvoiceSettingsService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceSettingsComponent());
    comp.credentials = { clientId: ' cid-1 ', clientSecret: 'top-secret', environment: 'Production', documentVersion: '1.1' };
    comp.saveCredentials();

    expect(service.saveCredentials).toHaveBeenCalledWith({
      clientId: 'cid-1',
      clientSecret: 'top-secret',
      environment: 'Production',
      documentVersion: '1.1',
    });
    expect(comp.credentials.clientSecret).toBe('');
    expect(comp.credentials.documentVersion).toBe('1.1');
    expect(service.getConnectionStatus).toHaveBeenCalled();

    comp.searchIdType = 'BRN';
    comp.searchIdValue = ' 202001001234 ';
    comp.searchTaxpayer();

    expect(service.searchTaxpayer).toHaveBeenCalledWith('BRN', '202001001234');
    expect(toaster.error).toHaveBeenCalledWith('LHDN Client ID is required.');
  });

  it('validates TIN + ID pair via EInvoiceService.validateTaxpayerTin', () => {
    const eInvoiceApi = {
      validateTaxpayerTin: vi.fn().mockReturnValue(of({ isValid: true, statusCode: 200, tin: 'C2584563200' })),
    };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceSettingsService, useValue: { getConnectionStatus: vi.fn().mockReturnValue(of({})) } },
        { provide: EInvoiceService, useValue: eInvoiceApi },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceSettingsComponent());
    comp.validateTinValue = ' C2584563200 ';
    comp.validateIdType = 'BRN';
    comp.validateIdValue = ' 202001012345 ';
    comp.validateTaxpayerTin();

    expect(eInvoiceApi.validateTaxpayerTin).toHaveBeenCalledWith({
      tin: 'C2584563200',
      idType: 'BRN',
      idValue: '202001012345',
    });
    expect(comp.tinValidationResult()?.isValid).toBe(true);
    expect(comp.isValidatingTin()).toBe(false);
  });

  it('flags missing certificate only when documentVersion is 1.1 and no certificate is configured', () => {
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceSettingsService, useValue: { getConnectionStatus: vi.fn().mockReturnValue(of({})) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceSettingsComponent());
    comp.status.set({ isConfigured: true, isConnected: false, isCertificateConfigured: false, documentVersion: '1.0' });
    comp.credentials.documentVersion = '1.0';
    expect(comp.isMissingCertificateForSignedVersion()).toBe(false);

    comp.credentials.documentVersion = '1.1';
    expect(comp.isMissingCertificateForSignedVersion()).toBe(true);

    comp.status.set({ isConfigured: true, isConnected: false, isCertificateConfigured: true, documentVersion: '1.1' });
    expect(comp.isMissingCertificateForSignedVersion()).toBe(false);
  });
});
