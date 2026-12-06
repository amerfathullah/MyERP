import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import {
  LostOpportunityComponent,
  filterLostOpportunityRows,
  sumLostOpportunityAmount,
} from './lost-opportunity.component';
import { SalesPipelineService } from '../../../proxy/crm/sales-pipeline.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import type { LostOpportunityRowDto } from '../../../proxy/crm/models';

describe('LostOpportunityComponent', () => {
  const sampleRows: LostOpportunityRowDto[] = [
    {
      id: 'opp-1',
      opportunityNumber: 'OPP-001',
      title: 'Enterprise Rollout',
      customerName: 'Omega Corp',
      lostReasons: 'Price too high',
      territory: 'Malaysia',
      salesStage: 'Proposal',
      opportunityAmount: 45000,
    },
    {
      id: 'opp-2',
      opportunityNumber: 'OPP-002',
      title: 'Cloud Migration',
      customerName: 'Beta Sdn Bhd',
      lostReasons: 'Competitor selected',
      territory: 'Singapore',
      salesStage: 'Negotiation',
      opportunityAmount: 25000,
    },
  ];

  it('filters lost opportunities across number, customer, reason, and territory', () => {
    expect(filterLostOpportunityRows(undefined, '')).toEqual([]);
    expect(filterLostOpportunityRows(sampleRows, '')).toHaveLength(2);
    expect(filterLostOpportunityRows(sampleRows, 'price')).toHaveLength(1);
    expect(filterLostOpportunityRows(sampleRows, 'singapore')[0].opportunityNumber).toBe('OPP-002');
  });

  it('sums lost opportunity amounts accurately', () => {
    expect(sumLostOpportunityAmount([])).toBe(0);
    expect(sumLostOpportunityAmount(sampleRows)).toBe(70000);
  });

  it('shows error toast and clears loading when loadReport fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: SalesPipelineService, useValue: { getLostOpportunityReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Lost opps failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1'), load: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LostOpportunityComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Lost opps failed');
  });
});
