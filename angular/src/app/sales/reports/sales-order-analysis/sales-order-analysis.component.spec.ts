import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalesOrderAnalysisComponent } from './sales-order-analysis.component';
import { SalesOrderAnalysisService } from '../../../proxy/sales/sales-order-analysis.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('SalesOrderAnalysisComponent', () => {
  it('surfaces backend error via ToasterService when loadReport fails', () => {
    const serviceMock = {
      getAnalysis: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'SO analysis query failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: SalesOrderAnalysisService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesOrderAnalysisComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('SO analysis query failed');
  });
});
