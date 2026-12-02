import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ExchangeRateRevaluationComponent } from './exchange-rate-revaluation.component';
import { ExchangeRateRevaluationService } from '../../proxy/accounting/exchange-rate-revaluation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ExchangeRateRevaluationComponent', () => {
  function createComponent(confirmStatus = Confirmation.Status.confirm) {
    const revServiceMock = {
      getList: vi.fn().mockReturnValue(of([])),
      getEligibleAccounts: vi.fn().mockReturnValue(of([])),
      createReversal: vi.fn().mockReturnValue(of({})),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };

    const injector = Injector.create({
      providers: [
        { provide: ExchangeRateRevaluationService, useValue: revServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ExchangeRateRevaluationComponent());
    return { comp, revServiceMock, toasterMock, confirmationMock };
  }

  it('aborts reversal when confirmation is dismissed', () => {
    const { comp, revServiceMock, confirmationMock } = createComponent(Confirmation.Status.reject);
    comp.reverse('je-1');
    expect(confirmationMock.warn).toHaveBeenCalledWith('::CreateReversalConfirmation', '::AreYouSure');
    expect(revServiceMock.createReversal).not.toHaveBeenCalled();
  });

  it('surfaces error toast when reversal fails after confirmation', () => {
    const { comp, revServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    revServiceMock.createReversal.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Period frozen' } } })));

    comp.reverse('je-1');

    expect(revServiceMock.createReversal).toHaveBeenCalledWith('je-1');
    expect(comp.reversingId).toBeNull();
    expect(toasterMock.error).toHaveBeenCalledWith('Period frozen');
  });

  it('surfaces error toast and clears isLoading when getEligibleAccounts fails', () => {
    const { comp, revServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    revServiceMock.getEligibleAccounts.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Missing exchange rate' } } }))
    );

    comp.getEligibleAccounts();

    expect(comp.isLoading).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Missing exchange rate');
  });
});
