import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import {
  OpportunitySummaryComponent,
  filterOpportunitySummaryRows,
  sumSummaryStageValues,
} from './opportunity-summary.component';
import { SalesPipelineService } from '../../../proxy/crm/sales-pipeline.service';
import { CompanyService } from '../../../proxy/core/company.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import type { OpportunitySummaryRowDto } from '../../../proxy/crm/models';

describe('OpportunitySummaryComponent', () => {
  const sampleRows: OpportunitySummaryRowDto[] = [
    {
      key: 'Sales',
      stageValues: { Qualification: 4, Proposal: 2, Closed: 1 },
    },
    {
      key: 'Support',
      stageValues: { Qualification: 1, Proposal: 0, Closed: 2 },
    },
  ];

  it('filters summary rows by grouping key', () => {
    expect(filterOpportunitySummaryRows(undefined, '')).toEqual([]);
    expect(filterOpportunitySummaryRows(sampleRows, '')).toHaveLength(2);
    expect(filterOpportunitySummaryRows(sampleRows, 'sales')).toHaveLength(1);
  });

  it('sums values across stage keys accurately', () => {
    expect(sumSummaryStageValues(sampleRows[0], ['Qualification', 'Proposal', 'Closed'])).toBe(7);
    expect(sumSummaryStageValues(sampleRows[1], ['Qualification', 'MissingStage'])).toBe(1);
  });

  it('shows error toast and clears loading when loadReport fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: SalesPipelineService, useValue: { getOpportunitySummaryBySalesStage: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Summary failed' } } }))) } },
        { provide: CompanyService, useValue: { getList: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1'), load: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OpportunitySummaryComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Summary failed');
  });
});
