import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { FirstResponseTimeComponent, computeOverallAverageResponseSeconds } from './first-response-time.component';
import { SalesPipelineService } from '../../../proxy/crm/sales-pipeline.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import type { FirstResponseTimeRowDto } from '../../../proxy/crm/models';

describe('FirstResponseTimeComponent', () => {
  it('computes average response seconds safely', () => {
    expect(computeOverallAverageResponseSeconds(undefined)).toBe(0);
    expect(computeOverallAverageResponseSeconds([])).toBe(0);

    const rows: FirstResponseTimeRowDto[] = [
      { creationDate: '2026-11-01', avgResponseTimeSeconds: 120, formattedResponseTime: '2m' },
      { creationDate: '2026-11-02', avgResponseTimeSeconds: 240, formattedResponseTime: '4m' },
    ];
    expect(computeOverallAverageResponseSeconds(rows)).toBe(180);
  });

  it('shows error toast and clears loading when loadReport fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: SalesPipelineService, useValue: { getFirstResponseTimeReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Response time failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1'), load: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new FirstResponseTimeComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Response time failed');
  });
});
