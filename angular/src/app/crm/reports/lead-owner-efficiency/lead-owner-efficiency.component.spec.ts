import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LeadOwnerEfficiencyComponent, filterLeadOwnerRows } from './lead-owner-efficiency.component';
import { CampaignEfficiencyService } from '../../../proxy/crm/campaign-efficiency.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import type { CampaignEfficiencyRowDto } from '../../../proxy/crm/models';

describe('LeadOwnerEfficiencyComponent', () => {
  const rows: CampaignEfficiencyRowDto[] = [
    {
      campaign: 'Ahmad Zaki',
      leadCount: 15,
      oppCount: 8,
      quotCount: 5,
      orderCount: 3,
      orderValue: 12000,
    },
    {
      campaign: 'Siti Nurhaliza',
      leadCount: 10,
      oppCount: 6,
      quotCount: 4,
      orderCount: 4,
      orderValue: 22000,
    },
  ];

  it('filters lead owner efficiency rows case-insensitively', () => {
    expect(filterLeadOwnerRows(undefined, '')).toEqual([]);
    expect(filterLeadOwnerRows(rows, '')).toHaveLength(2);
    expect(filterLeadOwnerRows(rows, 'ahmad')).toHaveLength(1);
    expect(filterLeadOwnerRows(rows, 'siti')[0].orderValue).toBe(22000);
  });

  it('shows error toast and clears loading when loadReport fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: CampaignEfficiencyService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Lead owner report failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1'), load: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeadOwnerEfficiencyComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Lead owner report failed');
  });
});
