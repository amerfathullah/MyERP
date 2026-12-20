import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { CurrencyExchangeSettingsComponent } from './currency-exchange-settings.component';
import { CurrencyExchangeSettingsService } from '../../proxy/accounting/currency-exchange-settings.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('CurrencyExchangeSettingsComponent', () => {
  it('tests API connection using active company currency instead of hardcoded MYR', () => {
    const service = {
      get: vi.fn().mockReturnValue(of({})),
      testConnection: vi.fn().mockReturnValue(of({ success: true, exchangeRate: 1.08 })),
    };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: CurrencyExchangeSettingsService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCurrency: () => 'USD' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CurrencyExchangeSettingsComponent());
    comp.testApi();

    expect(service.testConnection).toHaveBeenCalledWith(expect.objectContaining({
      fromCurrency: 'EUR',
      toCurrency: 'USD',
    }));
  });

  it('surfaces nested ABP data.detail and data.reason errors on testApi and save failure', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(of({})),
      testConnection: vi.fn().mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { detail: 'Provider endpoint blocked' }, message: 'Generic error' } } })),
      ),
      update: vi.fn().mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { reason: 'Access key required for provider' }, message: 'Save failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: CurrencyExchangeSettingsService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCurrency: () => 'MYR' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CurrencyExchangeSettingsComponent());
    comp.testApi();
    comp.save();

    expect(comp.testResult?.errorMessage).toBe('Provider endpoint blocked');
    expect(toaster.error).toHaveBeenCalledWith('Access key required for provider');
  });
});
