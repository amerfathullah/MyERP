import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ExchangeRateRevaluationService } from '../../proxy/accounting/exchange-rate-revaluation.service';
import { ExchangeRateRevaluationStatus as Status } from '../../proxy/accounting/exchange-rate-revaluation-status.enum';
import { DocumentStatus } from '../../proxy/core/document-status.enum';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ExchangeRateRevaluationDetailComponent } from './exchange-rate-revaluation-detail.component';
import { ExchangeRateRevaluationFormComponent } from './exchange-rate-revaluation-form.component';
import { ExchangeRateRevaluationListComponent } from './exchange-rate-revaluation-list.component';
import { journalState, totals, withRate } from './exchange-rate-revaluation.util';

const party = {
  accountId: 'ar', partyId: 'cust', balanceInAccountCurrency: 1000, balanceInCompanyCurrency: 4200,
  currentExchangeRate: 4.2, newExchangeRate: 4.5, newBalanceInCompanyCurrency: 4500, gainLoss: 300, zeroBalance: false,
};
const rest = { accountId: 'bank', partyId: null, newExchangeRate: 0, gainLoss: -50, zeroBalance: true };

function create<T>(type: new () => T, service: Record<string, unknown>, confirm = Confirmation.Status.confirm) {
  const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
  const router = { navigate: vi.fn() };
  const injector = Injector.create({
    providers: [
      { provide: ExchangeRateRevaluationService, useValue: service },
      { provide: ToasterService, useValue: toaster },
      { provide: Router, useValue: router },
      { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'err-1' } } } },
      { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(confirm)) } },
      { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
    ],
  });
  return { comp: runInInjectionContext(injector, () => new type()), toaster, router };
}

describe('revaluation calculation', () => {
  it('applies a new rate and keeps one-currency rests unchanged', () => {
    expect(withRate(party, 4.6)).toMatchObject({ newBalanceInCompanyCurrency: 4600, gainLoss: 400 });
    expect(withRate({ ...party, balanceInAccountCurrency: -500, balanceInCompanyCurrency: -2100 }, 4.5).gainLoss).toBe(-150);
    expect(withRate(rest, 9)).toBe(rest);
  });

  it('splits booked and unbooked totals', () => {
    expect(totals([party, rest])).toEqual({ booked: -50, unbooked: 300, total: 250 });
  });

  it('shows how far a submitted document has reached the ledger', () => {
    expect(journalState({ status: Status.Draft })).toBeNull();
    expect(journalState({ status: Status.Submitted })?.labelKey).toBe('::NotCreated');
    expect(journalState({ status: Status.Submitted, journalsCreated: true })?.labelKey).toBe('::Draft');
    expect(journalState({ status: Status.Submitted, journalsCreated: true, journalsPosted: true })?.labelKey).toBe('::Posted');
    expect(journalState({ status: Status.Submitted, journalsPosted: true, reversalsPosted: true })?.labelKey).toBe('::Reversed');
  });
});

describe('ExchangeRateRevaluationListComponent', () => {
  it('returns to the first page when the status filter changes', () => {
    const getList = vi.fn().mockReturnValue(of({ items: [{ id: 'err-1' }], totalCount: 11 }));
    const { comp } = create(ExchangeRateRevaluationListComponent, { getList });
    comp.changePage({ pageIndex: 1, pageSize: 10 });
    expect(getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-1', skipCount: 10 }));
    comp.filterByStatus(Status.Submitted);
    expect(getList).toHaveBeenLastCalledWith(expect.objectContaining({ status: Status.Submitted, skipCount: 0 }));
    expect(comp.totalCount()).toBe(11);
  });
});

describe('ExchangeRateRevaluationFormComponent', () => {
  it('sends only the rates the user changed', () => {
    const service = {
      getEligibleAccounts: vi.fn().mockReturnValue(of([party, rest])),
      create: vi.fn().mockReturnValue(of({ id: 'err-1' })),
    };
    const { comp, router } = create(ExchangeRateRevaluationFormComponent, service);
    comp.fetchAccounts();
    expect(comp.hasInvalidRate()).toBe(false);
    comp.changeRate(party, 4.6);
    expect(comp.hasUnsavedChanges()).toBe(true);
    comp.save();
    expect(service.create).toHaveBeenCalledWith(
      expect.objectContaining({ rates: [{ accountId: 'ar', partyId: 'cust', newExchangeRate: 4.6 }] }),
    );
    expect(comp.hasUnsavedChanges()).toBe(false);
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/exchange-rate-revaluation', 'err-1']);
  });

  it('does not save a missing rate, and drops rows when the date changes', () => {
    const service = { getEligibleAccounts: vi.fn().mockReturnValue(of([party])), create: vi.fn() };
    const { comp } = create(ExchangeRateRevaluationFormComponent, service);
    comp.fetchAccounts();
    comp.changeRate(party, 0);
    comp.save();
    expect(service.create).not.toHaveBeenCalled();
    comp.clear();
    expect(comp.rows()).toBeNull();
  });

  it('shows the server message when accounts cannot be read', () => {
    const service = {
      getEligibleAccounts: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Missing exchange rate' } } }))),
    };
    const { comp, toaster } = create(ExchangeRateRevaluationFormComponent, service);
    comp.fetchAccounts();
    expect(comp.isBusy()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Missing exchange rate');
  });
});

describe('ExchangeRateRevaluationDetailComponent', () => {
  const journal = (status: DocumentStatus, isReversal = false) => ({ id: `${status}-${isReversal}`, status, isReversal });

  it('offers reversal only for posted journals and cancel only when no journal is posted', () => {
    const service = { get: vi.fn() };
    const { comp } = create(ExchangeRateRevaluationDetailComponent, service);
    comp.doc.set({ status: Status.Submitted, journalsCreated: true, journals: [journal(DocumentStatus.Draft)] });
    expect([comp.canReverse(), comp.canCancel()]).toEqual([false, true]);
    comp.doc.set({ status: Status.Submitted, journalsPosted: true, journals: [journal(DocumentStatus.Posted)] });
    expect([comp.canReverse(), comp.canCancel()]).toEqual([true, false]);
    comp.doc.set({
      status: Status.Submitted, journalsPosted: true, reversalsPosted: true,
      journals: [journal(DocumentStatus.Posted), journal(DocumentStatus.Posted, true)],
    });
    expect([comp.canReverse(), comp.canCancel()]).toEqual([false, false]);
  });

  it('does nothing when the confirmation is dismissed', () => {
    const service = { get: vi.fn().mockReturnValue(of({ id: 'err-1' })), createReversals: vi.fn() };
    const { comp } = create(ExchangeRateRevaluationDetailComponent, service, Confirmation.Status.reject);
    comp.ngOnInit();
    comp.createReversals();
    expect(service.createReversals).not.toHaveBeenCalled();
  });
});
