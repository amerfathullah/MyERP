import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ExchangeRateRevaluationComponent } from './exchange-rate-revaluation.component';
import { ExchangeRateRevaluationService } from '../../proxy/accounting/exchange-rate-revaluation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { DocumentStatus } from '../../proxy/core/document-status.enum';

describe('ExchangeRateRevaluationComponent', () => {
  function createComponent(confirmStatus = Confirmation.Status.confirm, currency = 'MYR') {
    const revServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      getEligibleAccounts: vi.fn().mockReturnValue(of([])),
      createRevaluation: vi.fn().mockReturnValue(of({})),
      createReversal: vi.fn().mockReturnValue(of('rev-1')),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };

    const injector = Injector.create({
      providers: [
        { provide: ExchangeRateRevaluationService, useValue: revServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        {
          provide: CompanyContextService,
          useValue: {
            currentCompanyId: () => 'comp-1',
            currentCurrency: () => currency,
          },
        },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ExchangeRateRevaluationComponent());
    return { comp, revServiceMock, toasterMock, confirmationMock };
  }

  it('passes company currency and rounding allowance when fetching eligible accounts', () => {
    const { comp, revServiceMock } = createComponent(Confirmation.Status.confirm, 'SGD');
    comp.postingDate = '2026-06-30';
    comp.roundingAllowance = 0.02;

    comp.getEligibleAccounts();

    expect(revServiceMock.getEligibleAccounts).toHaveBeenCalledWith('comp-1', 'SGD', '2026-06-30', 0.02);
    expect(comp.hasFetched).toBe(true);
  });

  it('rejects out-of-range rounding allowance before calling API', () => {
    const { comp, revServiceMock, toasterMock } = createComponent();
    comp.roundingAllowance = 1;

    comp.getEligibleAccounts();

    expect(revServiceMock.getEligibleAccounts).not.toHaveBeenCalled();
    expect(toasterMock.warn).toHaveBeenCalledWith('::RoundingLossAllowanceRangeError');
  });

  it('recalculates gain/loss on inline rate override and submits rateOverrides', () => {
    const { comp, revServiceMock } = createComponent();
    revServiceMock.getEligibleAccounts.mockReturnValueOnce(
      of([
        {
          accountId: 'acc-1',
          accountName: 'USD Bank',
          accountCurrency: 'USD',
          balanceInAccountCurrency: 1000,
          balanceInCompanyCurrency: 4200,
          currentExchangeRate: 4.2,
          newExchangeRate: 4.5,
          newBalanceInCompanyCurrency: 4500,
          gainLoss: 300,
          zeroBalance: false,
        },
      ])
    );

    comp.getEligibleAccounts();
    expect(comp.totalGainLoss).toBe(300);

    comp.onNewRateChange(comp.eligibleAccounts[0], 4.65);
    expect(comp.eligibleAccounts[0].newBalanceInCompanyCurrency).toBe(4650);
    expect(comp.eligibleAccounts[0].gainLoss).toBe(450);
    expect(comp.totalGainLoss).toBe(450);

    comp.createRevaluation();
    expect(revServiceMock.createRevaluation).toHaveBeenCalledWith(
      expect.objectContaining({
        companyId: 'comp-1',
        roundingLossAllowance: 0.05,
        rateOverrides: [
          {
            accountId: 'acc-1',
            partyType: null,
            partyId: null,
            newExchangeRate: 4.65,
          },
        ],
      })
    );
  });

  it('allows creating reversal only for Posted revaluations without an active reversal', () => {
    const { comp } = createComponent();

    expect(comp.canCreateReversal({ id: 'je-1', status: DocumentStatus.Posted })).toBe(true);
    expect(comp.canCreateReversal({ id: 'je-1', status: DocumentStatus.Draft })).toBe(false);
    expect(comp.canCreateReversal({ id: 'je-1', status: DocumentStatus.Cancelled })).toBe(false);
    expect(
      comp.canCreateReversal({
        id: 'je-1',
        status: DocumentStatus.Posted,
        reversalJournalEntryId: 'rev-1',
      })
    ).toBe(false);
  });

  it('aborts reversal when confirmation is dismissed', () => {
    const { comp, revServiceMock, confirmationMock } = createComponent(Confirmation.Status.reject);
    comp.reverse('je-1');
    expect(confirmationMock.warn).toHaveBeenCalledWith('::CreateReversalDraftConfirmation', '::AreYouSure');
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
