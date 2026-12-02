import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CurrencyExchangeComponent } from './currency-exchange.component';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';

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
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CurrencyExchangeComponent());
    comp.deleteRate('ce-1');
    expect(serviceMock.delete).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.deleteRate('ce-1');
    expect(serviceMock.delete).toHaveBeenCalledWith('ce-1');
  });
});
