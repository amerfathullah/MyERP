import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PurchaseOrderAnalysisComponent } from './purchase-order-analysis.component';
import { PurchaseOrderAnalysisService } from '../../../proxy/purchasing/purchase-order-analysis.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('PurchaseOrderAnalysisComponent', () => {
  it('surfaces backend error via ToasterService when loadReport fails', () => {
    const serviceMock = {
      getAnalysis: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'PO analysis query failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: PurchaseOrderAnalysisService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PurchaseOrderAnalysisComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('PO analysis query failed');
  });
});
