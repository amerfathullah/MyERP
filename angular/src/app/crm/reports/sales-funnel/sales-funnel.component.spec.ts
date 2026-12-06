import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalesFunnelComponent, buildFunnelMetrics } from './sales-funnel.component';
import { SalesPipelineService } from '../../../proxy/crm/sales-pipeline.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import type { SalesFunnelStageItemDto } from '../../../proxy/crm/models';

describe('SalesFunnelComponent', () => {
  it('calculates bar widths and step-over-step conversion percentages', () => {
    const stages: SalesFunnelStageItemDto[] = [
      { title: 'Active Leads', value: 100, color: '#B03B46' },
      { title: 'Opportunities', value: 40, color: '#F09C00' },
      { title: 'Quotations', value: 20, color: '#0d6efd' },
      { title: 'Converted', value: 5, color: '#198754' },
    ];

    const metrics = buildFunnelMetrics(stages);
    expect(metrics).toHaveLength(4);
    expect(metrics[0].widthPercent).toBe(100);
    expect(metrics[0].stepConversionPercent).toBeNull();
    expect(metrics[1].widthPercent).toBe(40);
    expect(metrics[1].stepConversionPercent).toBe(40);
    expect(metrics[2].stepConversionPercent).toBe(50);
    expect(metrics[3].stepConversionPercent).toBe(25);
  });

  it('shows error toast and clears loading when loadReport fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: SalesPipelineService, useValue: { getSalesFunnel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Funnel failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesFunnelComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Funnel failed');
  });
});
