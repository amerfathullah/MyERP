import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CurrencyExchangeComponent } from './currency-exchange.component';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('CurrencyExchangeComponent', () => {
  it('requires confirmation before deleting an exchange rate', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: CurrencyExchangeService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCurrency: () => 'SGD' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CurrencyExchangeComponent());
    expect(comp.form.get('toCurrency')?.value).toBe('SGD');
    comp.deleteRate('ce-1');
    expect(serviceMock.delete).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.deleteRate('ce-1');
    expect(serviceMock.delete).toHaveBeenCalledWith('ce-1');
  });

  it('surfaces server error message on loadRates, addRate, and deleteRate failures', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load rates failed' } } }))),
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Duplicate rate' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Rate in use' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: CurrencyExchangeService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCurrency: () => 'USD' } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CurrencyExchangeComponent());
    expect(comp.form.get('fromCurrency')?.value).toBe('EUR');
    expect(comp.form.get('toCurrency')?.value).toBe('USD');
    comp.loadRates();
    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Load rates failed');

    comp.addRate();
    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate rate');

    comp.deleteRate('ce-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Rate in use');
  });

  it('prefers nested ABP data.detail and data.reason on currency exchange failures', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { detail: 'Rates table locked' } } } }))
      ),
      create: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { reason: 'Same currency not allowed' } } } }))
      ),
      delete: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { detail: 'Rate referenced by posted entry' } } } }))
      ),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: CurrencyExchangeService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCurrency: () => 'MYR' } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CurrencyExchangeComponent());
    comp.loadRates();
    expect(toasterMock.error).toHaveBeenCalledWith('Rates table locked');

    comp.addRate();
    expect(toasterMock.error).toHaveBeenCalledWith('Same currency not allowed');

    comp.deleteRate('ce-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Rate referenced by posted entry');
  });

  it('blocks same-currency pairs and uppercases currencies before create', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(of({ id: 'ce-1' })),
      delete: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: CurrencyExchangeService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCurrency: () => 'MYR' } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CurrencyExchangeComponent());
    comp.form.patchValue({ fromCurrency: 'myr', toCurrency: 'MYR', exchangeRate: 1 });
    comp.addRate();
    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(serviceMock.create).not.toHaveBeenCalled();

    comp.form.patchValue({ fromCurrency: 'sgd', toCurrency: 'myr', exchangeRate: 3.45 });
    comp.addRate();
    expect(serviceMock.create).toHaveBeenCalledWith(expect.objectContaining({
      fromCurrency: 'SGD',
      toCurrency: 'MYR',
    }));
  });
});
