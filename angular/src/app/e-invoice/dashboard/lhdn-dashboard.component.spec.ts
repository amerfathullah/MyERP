import { describe, it, expect, vi, beforeEach } from 'vitest';

vi.mock('@angular/core', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@angular/core')>();
  return {
    ...actual,
    effect: vi.fn(),
  };
});

import { Injector, runInInjectionContext, signal } from '@angular/core';
import { Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { LhdnDashboardComponent } from './lhdn-dashboard.component';
import { LhdnDashboardStore } from '../store/lhdn-dashboard.store';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('LhdnDashboardComponent', () => {
  let storeMock: any;
  let routerMock: any;
  let localizationMock: any;

  function createComponent(companyId = 'comp-1'): LhdnDashboardComponent {
    const companyContextMock = { load: vi.fn(), currentCompanyId: () => companyId };
    const injector = Injector.create({
      providers: [
        { provide: LhdnDashboardStore, useValue: storeMock },
        { provide: Router, useValue: routerMock },
        { provide: LocalizationService, useValue: localizationMock },
        { provide: CompanyContextService, useValue: companyContextMock },
      ],
    });
    const comp = runInInjectionContext(injector, () => new LhdnDashboardComponent());
    (comp as any).__companyContextMock = companyContextMock;
    return comp;
  }

  beforeEach(() => {
    storeMock = {
      salesStats: signal({ valid: 12, invalid: 2, submitted: 3, cancelled: 1, failed: 1, notSubmitted: 4 }),
      purchaseStats: signal({ valid: 5, invalid: 0, submitted: 1, cancelled: 0, failed: 0, notSubmitted: 2 }),
      monthlyTrend: signal([]),
      isLoading: signal(false),
      loadDashboard: vi.fn(),
      loadMonthlyTrend: vi.fn(),
    };
    routerMock = { navigate: vi.fn() };
    localizationMock = { instant: vi.fn((key: string) => key) };
  });

  it('exposes localized status cards matching store sales stats', () => {
    const comp = createComponent();
    const cards = comp.statusCards;

    expect(cards).toHaveLength(6);
    expect(cards.every(c => c.labelKey.startsWith('::'))).toBe(true);
    expect(cards[0]).toMatchObject({ labelKey: '::Valid', count: 12, statusFilter: 'Valid' });
    expect(cards[4]).toMatchObject({ labelKey: '::Failed', count: 1, statusFilter: 'Rejected' });
    expect(cards[5]).toMatchObject({ labelKey: '::NotSubmitted', count: 4, statusFilter: 'NotSubmitted' });
  });

  it('navigates to e-invoice reports with status filter when opening card', () => {
    const comp = createComponent();
    comp.openStatusReport('Valid');

    expect(routerMock.navigate).toHaveBeenCalledWith(['/e-invoice/reports'], {
      queryParams: { status: 'Valid' },
    });

    comp.openStatusReport('Valid', 'purchase');
    expect(routerMock.navigate).toHaveBeenLastCalledWith(['/e-invoice/reports'], {
      queryParams: { status: 'Valid', reportType: 'purchase' },
    });
  });

  it('passes active companyId to store on ngOnInit', () => {
    const comp = createComponent('comp-lhdn');
    comp.ngOnInit();

    expect((comp as any).__companyContextMock.load).toHaveBeenCalledTimes(1);
    expect(storeMock.loadDashboard).toHaveBeenCalledWith('comp-lhdn');
    expect(storeMock.loadMonthlyTrend).toHaveBeenCalledWith('comp-lhdn');
  });
});
