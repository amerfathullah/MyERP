import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CampaignEfficiencyComponent, filterCampaignRows } from './campaign-efficiency.component';
import { CampaignEfficiencyService } from '../../../proxy/crm/campaign-efficiency.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import type { CampaignEfficiencyRowDto } from '../../../proxy/crm/models';

describe('CampaignEfficiencyComponent', () => {
  const sampleRows: CampaignEfficiencyRowDto[] = [
    {
      campaign: 'Raya Promo 2026',
      leadCount: 25,
      oppCount: 10,
      quotCount: 6,
      orderCount: 4,
      orderValue: 18500,
      oppLeadRate: 40,
      quotLeadRate: 24,
      orderQuotRate: 66.67,
    },
    {
      campaign: 'LinkedIn Ads',
      leadCount: 12,
      oppCount: 3,
      quotCount: 2,
      orderCount: 1,
      orderValue: 4200,
      oppLeadRate: 25,
      quotLeadRate: 16.67,
      orderQuotRate: 50,
    },
  ];

  it('returns empty array when rows are undefined or empty', () => {
    expect(filterCampaignRows(undefined, '')).toEqual([]);
    expect(filterCampaignRows([], 'raya')).toEqual([]);
  });

  it('returns all rows when searchTerm is blank', () => {
    expect(filterCampaignRows(sampleRows, '   ')).toHaveLength(2);
  });

  it('filters campaign rows case-insensitively by campaign name', () => {
    const filtered = filterCampaignRows(sampleRows, 'raya');
    expect(filtered).toHaveLength(1);
    expect(filtered[0].campaign).toBe('Raya Promo 2026');
    expect(filtered[0].orderValue).toBe(18500);
  });

  it('shows error toast and clears loading when loadReport fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: CampaignEfficiencyService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Campaign report failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1'), load: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CampaignEfficiencyComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Campaign report failed');
  });
});
