import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { Sst02FilingComponent } from './sst02-filing.component';
import { TaxSummaryReportService } from '../../proxy/tax/tax-summary-report.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('Sst02FilingComponent', () => {
  it('surfaces backend error via ToasterService when generate fails', () => {
    const taxServiceMock = {
      getSst02FilingData: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'SST-02 period unavailable' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: TaxSummaryReportService, useValue: taxServiceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new Sst02FilingComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('SST-02 period unavailable');
  });

  it('prefers nested ABP data.detail and data.reason over generic message', () => {
    const taxServiceMock = {
      getSst02FilingData: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { reason: 'SST period locked' }, message: 'Failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: TaxSummaryReportService, useValue: taxServiceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new Sst02FilingComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('SST period locked');
  });
});
