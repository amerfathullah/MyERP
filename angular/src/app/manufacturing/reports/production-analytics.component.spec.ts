import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { ProductionAnalyticsComponent } from './production-analytics.component';
import { ProductionAnalyticsService } from '../../proxy/manufacturing/production-analytics.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ProductionAnalyticsComponent', () => {
  it('stops loading and surfaces an error toast when loading analytics fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getAnalytics: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Analytics unavailable' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: ProductionAnalyticsService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProductionAnalyticsComponent());
    comp.loadData();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Analytics unavailable');
  });
});
