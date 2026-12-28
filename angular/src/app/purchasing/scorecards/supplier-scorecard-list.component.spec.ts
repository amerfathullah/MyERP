import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SupplierScorecardListComponent } from './supplier-scorecard-list.component';
import { SupplierScorecardService } from '../../proxy/purchasing/supplier-scorecard.service';

describe('SupplierScorecardListComponent', () => {
  it('evaluates enforcement only against active standing band and supports confirmed delete', () => {
    const standings = [
      { name: 'Poor', minScore: 0, maxScore: 40, preventPos: true, preventRfqs: true },
      { name: 'Average', minScore: 40, maxScore: 70, warnPos: true, warnRfqs: false },
      { name: 'Good', minScore: 70, maxScore: 100, preventPos: false, preventRfqs: false },
    ];
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const service = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'sc-good', supplierName: 'Good Co', score: 100, standings },
          { id: 'sc-warn', supplierName: 'Warn Co', score: 40, standings },
          { id: 'sc-poor', supplierName: 'Poor Co', score: 25, standings },
        ],
        totalCount: 3,
      })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };

    const injector = Injector.create({
      providers: [
        { provide: SupplierScorecardService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierScorecardListComponent());
    comp.ngOnInit();

    expect(comp.hasEnforcement(comp.scorecards[0])).toBe(false);
    expect(comp.isPoBlocked(comp.scorecards[0])).toBe(false);

    expect(comp.hasEnforcement(comp.scorecards[1])).toBe(true);
    expect(comp.isPoWarned(comp.scorecards[1])).toBe(true);
    expect(comp.isPoBlocked(comp.scorecards[1])).toBe(false);

    expect(comp.hasEnforcement(comp.scorecards[2])).toBe(true);
    expect(comp.isPoBlocked(comp.scorecards[2])).toBe(true);
    expect(comp.isRfqBlocked(comp.scorecards[2])).toBe(true);

    comp.delete(comp.scorecards[2]);
    expect(service.delete).toHaveBeenCalledWith('sc-poor');
  });
});
