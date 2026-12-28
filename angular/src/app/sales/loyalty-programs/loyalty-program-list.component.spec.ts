import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LoyaltyProgramListComponent } from './loyalty-program-list.component';
import { LoyaltyProgramService } from '../../proxy/sales/loyalty-program.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('LoyaltyProgramListComponent', () => {
  it('scopes displayed loyalty programs to active company', () => {
    const service = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'lp-a', companyId: 'co-1', name: 'A Rewards' },
          { id: 'lp-b', companyId: 'co-2', name: 'B Rewards' },
        ],
        totalCount: 2,
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: LoyaltyProgramService, useValue: service },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LoyaltyProgramListComponent());
    comp.ngOnInit();

    expect(comp.programs.map(p => p.id)).toEqual(['lp-a']);
    expect(comp.totalCount).toBe(1);
  });
});
