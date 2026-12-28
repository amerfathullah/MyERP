import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { ActivatedRoute } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { SupplierScorecardDetailComponent } from './supplier-scorecard-detail.component';
import { SupplierScorecardService } from '../../proxy/purchasing/supplier-scorecard.service';

describe('SupplierScorecardDetailComponent', () => {
  it('derives preventPurchaseOrders and preventRfqs from active standing band', () => {
    const getSpy = vi.fn().mockReturnValue(of({
      id: 'sc-1',
      score: 25,
      currentStanding: 'Poor',
      periodType: 'Monthly',
      standings: [
        { name: 'Poor', minScore: 0, maxScore: 39, preventPos: true, preventRfqs: true },
        { name: 'Good', minScore: 70, maxScore: 100, preventPos: false, preventRfqs: false },
      ],
      criteria: [],
    }));

    const injector = Injector.create({
      providers: [
        { provide: SupplierScorecardService, useValue: { get: getSpy, submitPeriod: vi.fn(), updateScore: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sc-1' } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierScorecardDetailComponent());
    comp.ngOnInit();

    expect(comp.activeStanding?.name).toBe('Poor');
    expect(comp.preventPurchaseOrders).toBe(true);
    expect(comp.preventRfqs).toBe(true);

    comp.scorecard = { ...comp.scorecard!, score: 85 };
    expect(comp.activeStanding?.name).toBe('Good');
    expect(comp.preventPurchaseOrders).toBe(false);
    expect(comp.preventRfqs).toBe(false);
  });

  it('uses half-open [min, max) boundaries except top band and loads period history', () => {
    const standings = [
      { name: 'Poor', minScore: 0, maxScore: 40, preventPos: true, preventRfqs: true },
      { name: 'Average', minScore: 40, maxScore: 70, preventPos: false, preventRfqs: false },
      { name: 'Good', minScore: 70, maxScore: 100, preventPos: false, preventRfqs: false },
    ];
    const service = {
      get: vi.fn().mockReturnValue(of({ id: 'sc-1', supplierName: 'Acme', score: 40, standings, criteria: [] })),
      getPeriods: vi.fn().mockReturnValue(of([{ id: 'p-1', startDate: '2026-01-01', endDate: '2026-01-31', totalScore: 40 }])),
      submitPeriod: vi.fn(),
      updateScore: vi.fn(),
    };

    const injector = Injector.create({
      providers: [
        { provide: SupplierScorecardService, useValue: service },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sc-1' } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierScorecardDetailComponent());
    comp.ngOnInit();

    expect(comp.periods.length).toBe(1);
    expect(comp.isCurrentStanding(standings[0])).toBe(false);
    expect(comp.isCurrentStanding(standings[1])).toBe(true);
    expect(comp.activeStanding?.name).toBe('Average');

    comp.scorecard = { ...comp.scorecard!, score: 100 };
    expect(comp.isCurrentStanding(standings[2])).toBe(true);
  });
});
