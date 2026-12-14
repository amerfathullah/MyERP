import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { PurchaseAnalyticsComponent } from './purchase-analytics.component';
import { PurchaseAnalyticsService } from '../../../proxy/purchasing/purchase-analytics.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('PurchaseAnalyticsComponent guards and error surfacing', () => {
  it('blocks inverted date range and surfaces nested ABP error details on report failure', () => {
    const toaster = { warn: vi.fn(), error: vi.fn() };
    const service = {
      getReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { detail: 'Analytics range too wide' } } } }))
      ),
    };

    const injector = Injector.create({
      providers: [
        { provide: PurchaseAnalyticsService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PurchaseAnalyticsComponent());
    comp.fromDate = '2026-08-01';
    comp.toDate = '2026-01-01';
    comp.loadReport();
    expect(toaster.warn).toHaveBeenCalledWith('::InvalidDateRange');
    expect(service.getReport).not.toHaveBeenCalled();

    comp.fromDate = '2026-01-01';
    comp.toDate = '2026-08-01';
    comp.loadReport();
    expect(toaster.error).toHaveBeenCalledWith('Analytics range too wide');
    expect(comp.isLoading()).toBe(false);
  });
});
