import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { TaxSummaryReportComponent } from './tax-summary-report.component';
import { TaxSummaryReportService } from '../../proxy/tax/tax-summary-report.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('TaxSummaryReportComponent', () => {
  it('surfaces error toast when tax summary generation fails', () => {
    const reportMock = {
      getTaxSummary: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Tax period invalid' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: TaxSummaryReportService, useValue: reportMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TaxSummaryReportComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Tax period invalid');
  });

  it('prefers nested ABP data.detail error over generic message', () => {
    const reportMock = {
      getTaxSummary: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { detail: 'Company currency missing' }, message: 'Failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: TaxSummaryReportService, useValue: reportMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TaxSummaryReportComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Company currency missing');
  });
});
