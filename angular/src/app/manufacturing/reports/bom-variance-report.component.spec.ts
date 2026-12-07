import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { BomVarianceReportComponent } from './bom-variance-report.component';
import { BomVarianceReportService } from '../../proxy/manufacturing/bom-variance-report.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BomVarianceReportComponent', () => {
  it('stops loading and surfaces an error toast when loading BOM variance fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'BOM variance unavailable' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: BomVarianceReportService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomVarianceReportComponent());
    comp.loadData();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('BOM variance unavailable');
  });
});
