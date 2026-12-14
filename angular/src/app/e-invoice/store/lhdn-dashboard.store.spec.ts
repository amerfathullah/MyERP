import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { of, throwError } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { LhdnDashboardStore } from './lhdn-dashboard.store';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('LhdnDashboardStore', () => {
  function createStore(companyId = 'comp-1') {
    const eInvoiceMock = {
      getDashboardStats: vi.fn().mockReturnValue(of({
        salesValid: 10,
        salesInvalid: 2,
        salesSubmitted: 3,
        salesCancelled: 1,
        salesFailed: 0,
        salesNotSubmitted: 4,
        purchaseValid: 5,
        purchaseInvalid: 1,
        purchaseSubmitted: 2,
        purchaseCancelled: 0,
        purchaseFailed: 0,
        purchaseNotSubmitted: 1,
      })),
      getMonthlyTrend: vi.fn().mockReturnValue(of([
        { month: 'Jun 2026', valid: 10, invalid: 2, submitted: 3 },
      ])),
    };
    const toasterMock = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        LhdnDashboardStore,
        { provide: EInvoiceService, useValue: eInvoiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => companyId } },
      ],
    });
    const store = runInInjectionContext(injector, () => injector.get(LhdnDashboardStore));
    return { store, eInvoiceMock, toasterMock };
  }

  it('scopes getDashboardStats and getMonthlyTrend to active company by default', () => {
    const { store, eInvoiceMock } = createStore('comp-active');

    store.loadDashboard();
    store.loadMonthlyTrend();

    expect(eInvoiceMock.getDashboardStats).toHaveBeenCalledWith('comp-active');
    expect(eInvoiceMock.getMonthlyTrend).toHaveBeenCalledWith('comp-active');
    expect(store.salesStats().valid).toBe(10);
    expect(store.monthlyTrend()).toHaveLength(1);
  });

  it('recovers after an API error and still handles subsequent company switches', () => {
    const { store, eInvoiceMock, toasterMock } = createStore('comp-1');
    eInvoiceMock.getDashboardStats.mockReturnValueOnce(throwError(() => new Error('network')));

    store.loadDashboard('comp-1');
    expect(toasterMock.error).toHaveBeenCalledWith('::FailedToLoad');
    expect(store.isLoading()).toBe(false);

    store.loadDashboard('comp-2');
    expect(eInvoiceMock.getDashboardStats).toHaveBeenLastCalledWith('comp-2');
    expect(store.salesStats().valid).toBe(10);
  });
});
