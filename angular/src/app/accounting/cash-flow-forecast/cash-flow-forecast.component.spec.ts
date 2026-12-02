import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CashFlowForecastService } from '../../proxy/accounting/cash-flow-forecast.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CashFlowForecastComponent } from './cash-flow-forecast.component';

describe('CashFlowForecastComponent', () => {
  it('surfaces error toast and clears loading when loadForecast fails', () => {
    const forecastService = {
      getForecast: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Forecast query failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: CashFlowForecastService, useValue: forecastService },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CashFlowForecastComponent());
    comp.loadForecast();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Forecast query failed');
  });
});
